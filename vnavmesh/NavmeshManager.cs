using Dalamud.Bindings.ImGui;
using Navmesh.Localization;
using Dalamud.Game.ClientState.Conditions;
using DotRecast.Detour;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using Navmesh.Movement;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Navmesh;

// manager that loads navmesh matching current zone and performs async pathfinding queries
public sealed class NavmeshManager : IDisposable
{
	public bool UseRaycasts = true;
	public bool UseStringPulling = true;

	public string CurrentKey { get; private set; } = ""; // unique string representing currently loaded navmesh
	public Navmesh? Navmesh { get; private set; }
	public NavmeshQuery? Query { get; private set; }
	// Mesh and query references can outlive a clear request or still be undergoing pruning.
	public bool IsReady { get; private set; }
	public event Action<Navmesh?, NavmeshQuery?>? OnNavmeshChanged;

	private volatile float _loadTaskProgress = -1;
	public float LoadTaskProgress => _loadTaskProgress; // negative if load task is not running, otherwise in [0, 1] range

	private volatile bool _loadTaskPending;
	private volatile bool _isBuildCancelled;
	public bool IsBuildCancelled => _isBuildCancelled;
	public bool IsBuildActive => _loadTaskProgress >= 0 || _loadTaskPending;

	private CancellationTokenSource? _currentCTS; // this is signalled when mesh is unloaded; cancels both mesh load and all linked query tasks
	private CancellationTokenSource? _queryCTS; // linked to _currentCTS; signalled to cancel queued/in-progress pathfinding queries without reloading the mesh
	private Task _lastLoadQueryTask; // we limit the concurrency to max 1 running task (otherwise we'd need multiple Query objects, which aren't lightweight); note that each task completes on main thread!

	private int _numPublicPathfinds;
	private int _numBackgroundPathfinds;
	public bool PathfindInProgress => Volatile.Read(ref _numPublicPathfinds) > 0;
	public int NumQueuedPathfindRequests => Math.Max(0, Volatile.Read(ref _numPublicPathfinds) - 1);
	internal bool HasAnyActivePathfinds => Volatile.Read(ref _numPublicPathfinds) + Volatile.Read(ref _numBackgroundPathfinds) > 0;

	private DirectoryInfo _cacheDir;
	private bool _disposed;
	private sealed record BuildInfo(NavmeshCustomization Customization, int Version);
	private sealed record OutdatedCheckCache(Navmesh? Mesh, int ConfigRev, int BuildVer, bool Cancelled, bool IsOutdated);

	private NavmeshCustomization? _loadedCustomization;
	private volatile BuildInfo? _lastBuildInfo;
	private OutdatedCheckCache? _outdatedCheckCache;

	public bool IsCurrentNavmeshOutdated
	{
		get
		{
			var mesh = Navmesh;
			var cancelled = _isBuildCancelled;
			var lastBuild = _lastBuildInfo;
			var cust = mesh != null ? _loadedCustomization : (cancelled ? lastBuild?.Customization : null);
			if (cust == null)
				return false;
			var currentVer = mesh != null ? mesh.CustomizationVersion : lastBuild!.Version;
			var rev = Service.Config.Revision;
			if (_outdatedCheckCache is { } cache && ReferenceEquals(cache.Mesh, mesh) && cache.ConfigRev == rev && cache.BuildVer == currentVer && cache.Cancelled == cancelled)
				return cache.IsOutdated;
			var effective = Service.Config.GetEffectiveNavmeshSettings(cust);
			var expected = NavmeshSettings.ComputeEffectiveVersion(cust, effective);
			var outdated = currentVer != expected;
			_outdatedCheckCache = new(mesh, rev, currentVer, cancelled, outdated);
			return outdated;
		}
	}

	public unsafe NavmeshManager(DirectoryInfo cacheDir)
	{
		_cacheDir = cacheDir;
		cacheDir.Create(); // ensure directory exists

		// prepare a task with correct task scheduler that other tasks can be chained off
		_lastLoadQueryTask = Service.Framework.Run(() => Log("Tasks kicked off"));
	}

	public void Dispose()
	{
		_disposed = true;
		Log("Disposing");
		ClearState();
	}

	private string _observedKey = "";
	private int _loadGeneration;

	internal (string Key, int Generation) CaptureZone()
	{
		var key = GetCurrentKey();
		if (_observedKey != key)
		{
			_observedKey = key;
			++_loadGeneration;
		}
		return (key, _loadGeneration);
	}

	public void Update()
	{
		var curKey = CaptureZone().Key;
		if (curKey != CurrentKey)
		{
			// navmesh needs to be reloaded
			if (!Service.Config.AutoLoadNavmesh)
			{
				if (CurrentKey.Length == 0)
					return; // nothing is loaded, and auto-load is forbidden
				curKey = ""; // just unload existing mesh
			}
			Log($"Starting transition from '{CurrentKey}' to '{curKey}'");
			Load(curKey, true);
			// mesh load is now in progress
		}
	}

	public bool CancelBuild()
	{
		if (_disposed || _currentCTS == null || (_loadTaskProgress < 0 && !_loadTaskPending))
			return false;

		Log($"Cancelling current build for '{CurrentKey}'");
		_isBuildCancelled = true;
		ClearState();
		return true;
	}

	public bool Reload(bool allowLoadFromCache)
	{
		var key = GetCurrentKey();
		if (key.Length == 0 || _disposed)
			return false;

		Load(key, allowLoadFromCache);
		return true;
	}

	private void Load(string key, bool allowLoadFromCache)
	{
		if (key != CurrentKey)
			_lastBuildInfo = null;
		CurrentKey = key;
		_isBuildCancelled = false;
		ClearState();
		if (CurrentKey.Length > 0)
		{
			_loadTaskPending = true;
			var cts = _currentCTS = new();
			_queryCTS = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
			ExecuteWhenIdle(async cancel =>
			{
				_loadTaskProgress = 0;

				using var resetLoadProgress = new OnDispose(() =>
				{
					_loadTaskProgress = -1;
					_loadTaskPending = false;
				});

				var waitStart = DateTime.Now;

				while (InCutscene)
				{
					if ((DateTime.Now - waitStart).TotalSeconds >= 5)
					{
						waitStart = DateTime.Now;
						Log("waiting for cutscene");
					}
					await Service.Framework.DelayTicks(1, cancel);
				}

				var (cacheKey, scene) = await Service.Framework.Run(() =>
				{
					var scene = new SceneDefinition();
					scene.FillFromActiveLayout();
					var cacheKey = GetCacheKey(scene);
					return (cacheKey, scene);
				}, cancel);

				Log($"Kicking off build for '{cacheKey}' (reload={allowLoadFromCache})");
				var navmesh = await Task.Run(() => BuildNavmesh(scene, cacheKey, allowLoadFromCache, cancel), cancel);
				Log($"Mesh loaded: '{cacheKey}'");
				_loadedCustomization = NavmeshCustomizationRegistry.ForTerritory(scene.TerritoryID);
				Navmesh = navmesh;
				Query = new(Navmesh);

				var ff = await FloodFill.GetAsync();
				cancel.ThrowIfCancellationRequested();
				if (ff.TryLookup(scene.TerritoryID, out var points))
					Prune(points);

				IsReady = true;
				OnNavmeshChanged?.Invoke(Navmesh, Query);
			}, cts.Token);
		}
	}

	public bool ClearAllCacheAndRebuild()
	{
		var key = GetCurrentKey();
		if (key.Length == 0 || _disposed)
			return false;

		ClearState();
		ExecuteWhenIdle(async _ =>
		{
			var deleted = await Task.Run(DeleteAllCacheFiles);
			LogInfo($"Cleared {deleted} cached navmesh file(s)");
			var clearMsg = CurrentKey.Length > 0 ? Loc.Format("chat.cleared_cache_rebuilding", deleted) : Loc.Format("chat.cleared_cache", deleted);
			Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {clearMsg}");
		}, default);
		Load(key, false);
		return true;
	}

	private int DeleteAllCacheFiles()
	{
		if (!_cacheDir.Exists)
			return 0;

		int deleted = 0;
		foreach (var pattern in new[] { "*.navmesh", "*.navmesh.part", "*.navmesh.tmp" })
		{
			foreach (var file in _cacheDir.EnumerateFiles(pattern))
			{
				try
				{
					file.Delete();
					if (pattern != "*.navmesh.tmp")
						++deleted;
				}
				catch (Exception ex)
				{
					Service.Log.Error($"[NavmeshManager] Failed to delete cache file '{file.FullName}': {ex}");
				}
			}
		}
		return deleted;
	}

	internal void ReplaceMesh(Navmesh mesh, (string Key, int Generation) zone)
	{
		if (_disposed || zone.Key.Length == 0 || zone != CaptureZone())
			return;

		_isBuildCancelled = false;
		ClearState();
		CurrentKey = zone.Key;
		var cts = _currentCTS = new();
		_queryCTS = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
		ExecuteWhenIdle(() =>
		{
			if (_disposed || cts.IsCancellationRequested || GetCurrentKey() != zone.Key)
				return;
			Navmesh = mesh;
			Query = new(Navmesh);
			IsReady = true;
			Log($"Mesh replaced");
			OnNavmeshChanged?.Invoke(Navmesh, Query);
		}, cts.Token);
	}

	private static bool InCutscene => Service.Condition[ConditionFlag.WatchingCutscene] || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent];

	public void CancelAllQueries()
	{
		if (_disposed || _currentCTS == null || !HasAnyActivePathfinds)
			return;

		var oldQueryCts = _queryCTS;
		_queryCTS = CancellationTokenSource.CreateLinkedTokenSource(_currentCTS.Token);
		if (oldQueryCts != null)
		{
			Log("Cancelling all pathfinding queries");
			oldQueryCts.Cancel();
			ExecuteWhenIdle(() => oldQueryCts.Dispose(), default);
		}
	}

	public Task<MacroRoute> QueryRoute(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0, bool allowVariety = false, bool isBackground = false, float naturalness = 0)
	{
		if (_currentCTS == null || _queryCTS == null)
			throw new Exception($"Can't initiate query - navmesh is not loaded");

		// Snapshot config on the caller thread before hopping to the worker thread.
		var routeToleranceRatio = allowVariety ? Service.Config.RouteToleranceRatio : 0f;
		var allowVolumePerturbation = allowVariety && Service.Config.VarietyFactor > 0f;

		// task can be cancelled by navmesh reload (_currentCTS), query-only cancellation (_queryCTS), or external token
		var combined = CancellationTokenSource.CreateLinkedTokenSource(_queryCTS.Token, externalCancel);
		if (isBackground)
			Interlocked.Increment(ref _numBackgroundPathfinds);
		else
			Interlocked.Increment(ref _numPublicPathfinds);
		var task = ExecuteWhenIdle(async cancel =>
		{
			LogInfo($"Kicking off pathfind from {from} to {to}");
			var route = await Task.Run(() =>
			{
				combined.Token.ThrowIfCancellationRequested();
				if (Query == null)
					throw new Exception($"Can't pathfind, navmesh did not build successfully");
				Log($"Executing pathfind from {from} to {to}");
				if (flying)
				{
					var volWaypoints = Query.PathfindVolume(from, to, UseRaycasts, UseStringPulling, combined.Token, avoidCenter, avoidRadius, allowPerturbation: allowVolumePerturbation);
					return new MacroRoute
					{
						Waypoints = volWaypoints,
						IsFlying = true,
						OriginalDestination = to,
						DestinationTolerance = range,
					};
				}

				var activeAvoidCenter = avoidRadius > 0 ? avoidCenter : null;
				var effectiveTolerance = routeToleranceRatio;
				var forceAvoidFilter = false;
				if (activeAvoidCenter is { } ac && effectiveTolerance > 0f)
				{
					var safeMargin = avoidRadius + 1f;
					var endpointsOutsideAvoid = NavmeshQuery.DistanceXZ(from, ac) > safeMargin && NavmeshQuery.DistanceXZ(to, ac) > safeMargin;
					if (endpointsOutsideAvoid)
						forceAvoidFilter = true;
					else
						effectiveTolerance = 0f;
				}

				IDtQueryFilter? filter = activeAvoidCenter is { } center && (forceAvoidFilter || NavmeshQuery.SegmentEntersAvoid(from, to, center, avoidRadius))
					? new NavmeshQuery.AvoidRadiusFilter(center, avoidRadius)
					: null;
				var ground = Query.PathfindGroundRoute(from, to, UseRaycasts, UseStringPulling, range, combined.Token, filter, routeToleranceRatio: effectiveTolerance, avoidCenter: activeAvoidCenter, avoidRadius: avoidRadius);
				if ((naturalness > 0 || effectiveTolerance > 0) && activeAvoidCenter == null && Navmesh != null)
					GroundRouteOptimizer.Optimize(ground, Navmesh, naturalness, effectiveTolerance, combined.Token);
				return ground;
			}, combined.Token);
			Log($"Pathfinding done: {route.Waypoints.Count} waypoints");
			return route;
		}, combined.Token);
		_ = task.ContinueWith(_ =>
		{
			if (isBackground)
				Interlocked.Decrement(ref _numBackgroundPathfinds);
			else
				Interlocked.Decrement(ref _numPublicPathfinds);
			combined.Dispose();
		}, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
		return task;
	}

	public async Task<List<Waypoint>> QueryPath(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0, bool allowVariety = false, bool isBackground = false)
	{
		var route = await QueryRoute(from, to, flying, range, externalCancel, avoidCenter, avoidRadius, allowVariety, isBackground);
		return route.Waypoints;
	}

	public async Task<List<Vector3>> QueryPathBasic(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0)
	{
		var route = await QueryRoute(from, to, flying, range, externalCancel, avoidCenter, avoidRadius, allowVariety: Service.Config.ApplyVarietyToIpcPathfind);
		return [.. route.Waypoints.Select(w => w.Position)];
	}
	// note: pixelSize should be power-of-2
	public (Vector3 min, Vector3 max) BuildBitmap(List<Vector3> starting, string filename, float pixelSize, AABB? mapBounds = null)
	{
		if (Navmesh == null || Query == null)
			throw new InvalidOperationException($"Can't build bitmap - navmesh creation is in progress");

		bool inBounds(Vector3 vert) => mapBounds is not AABB aabb || vert.X >= aabb.Min.X && vert.Y >= aabb.Min.Y && vert.Z >= aabb.Min.Z && vert.X <= aabb.Max.X && vert.Y <= aabb.Max.Y && vert.Z <= aabb.Max.Z;

		var startPolys = starting.Select(p => Query.FindNearestMeshPoly(p));
		var reachablePolys = Query.FindReachableMeshPolys([.. startPolys]);

		HashSet<long> polysInbounds = [];

		Vector3 min = new(1024), max = new(-1024);
		foreach (var p in reachablePolys)
		{
			Navmesh.Mesh.GetTileAndPolyByRefUnsafe(p, out var tile, out var poly);
			for (int i = 0; i < poly.vertCount; ++i)
			{
				var v = NavmeshBitmap.GetVertex(tile, poly.verts[i]);
				if (!inBounds(v))
					goto cont;

				min = Vector3.Min(min, v);
				max = Vector3.Max(max, v);
				//Service.Log.Debug($"{p:X}.{i}= {v}");
			}

			polysInbounds.Add(p);

		cont:;
		}
		//Service.Log.Debug($"bounds: {min}-{max}");

		var bitmap = new NavmeshBitmap(min, max, pixelSize);
		foreach (var p in polysInbounds)
		{
			bitmap.RasterizePolygon(Navmesh.Mesh, p);
		}
		bitmap.Save(filename);
		Service.Log.Debug($"Generated nav bitmap '{filename}' @ {string.Join(", ", starting)}: {bitmap.MinBounds}-{bitmap.MaxBounds}");
		return (bitmap.MinBounds, bitmap.MaxBounds);
	}

	public void Envelope(Vector3 starting)
	{
		if (Query == null || Navmesh == null)
			return;

		var startPoly = Query.FindNearestMeshPoly(starting);
		var reachablePolys = Query.FindReachableMeshPolys([startPoly]);

		using var mw = new MemoryStream();
		using (var b = new StreamWriter(mw))
		{
			foreach (var p in reachablePolys)
			{
				Navmesh.Mesh.GetTileAndPolyByRefUnsafe(p, out var tile, out var poly);
				for (var i = 0; i < poly.vertCount; i++)
				{
					var v = NavmeshBitmap.GetVertex(tile, poly.verts[i]);
					b.Write($"{v.X:f3},{v.Z:f3};");
				}
				b.Write("\n");
			}

			b.Flush();
		}
		ImGui.SetClipboardText(mw.GetBuffer());
	}

	// if non-empty string is returned, active layout is ready
	private unsafe string GetCurrentKey()
	{
		var layout = LayoutWorld.Instance()->ActiveLayout;
		if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
			return ""; // layout not ready

		var filter = LayoutUtils.FindFilter(layout);
		var filterKey = filter != null ? filter->Key : 0;

		var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId);

		// CE always has a festival layer (i hope). the non-festival layout is briefly loaded when entering the zone, which triggers a useless mesh build (which is also expensive because the zone is large)
		if (terrRow?.TerritoryIntendedUse.RowId == 60)
		{
			var fest = layout->ActiveFestivals[0];
			if (fest.Id == 0 && fest.Phase == 0)
				return "";
		}

		var sgs = LayoutUtils.GetZoneSharedGroupsEnabled(filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId);

		return $"{terrRow?.RowId}//{terrRow?.Bg}//{filterKey:X}//{LayoutUtils.FestivalsString(layout->ActiveFestivals)}//{string.Join('.', sgs)}";
	}

	internal static unsafe string GetCacheKey(SceneDefinition scene)
	{
		// note: festivals are active globally, but majority of zones don't have festival-specific layers, so we only want real ones in the cache key
		var layout = LayoutWorld.Instance()->ActiveLayout;
		var filter = LayoutUtils.FindFilter(layout);
		var filterKey = filter != null ? filter->Key : 0;
		var terrId = filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId;
		var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(terrId);

		static string numbers<T>(IEnumerable<T> nums) where T : INumber<T> => string.Join('.', nums.Select(n => n.ToString("X", CultureInfo.InvariantCulture)));

		return $"{terrRow?.Bg.ToString().Replace('/', '_')}__{filterKey:X}__{numbers(scene.FestivalLayers)}__{numbers(scene.ZoneSGs)}";
	}

	private void ClearState()
	{
		++_loadGeneration;
		if (_currentCTS == null)
			return; // already cleared

		var cts = _currentCTS;
		var queryCts = _queryCTS;
		IsReady = false;
		_currentCTS = null;
		_queryCTS = null;
		_loadTaskPending = false;
		cts.Cancel();
		queryCts?.Cancel();
		Log("Queueing state clear");
		ExecuteWhenIdle(() =>
		{
			Log("Clearing state");
			queryCts?.Dispose();
			cts.Dispose();
			OnNavmeshChanged?.Invoke(null, null);
			_loadedCustomization = null;
			Query = null;
			Navmesh = null;
		}, default);
	}

	private Navmesh BuildNavmesh(SceneDefinition scene, string cacheKey, bool allowLoadFromCache, CancellationToken cancel)
	{
		Log($"Build task started: '{cacheKey}'");
		var customization = NavmeshCustomizationRegistry.ForTerritory(scene.TerritoryID);
		var effectiveSettings = Service.Config.GetEffectiveNavmeshSettings(customization);
		var expectedVersion = NavmeshSettings.ComputeEffectiveVersion(customization, effectiveSettings);
		_lastBuildInfo = new(customization, expectedVersion);
		Log($"Customization for '{scene.TerritoryID}': {customization.GetType()} (expectedVersion={expectedVersion}, custom={Service.Config.UseCustomNavmeshSettings})");

		var layers = scene.FestivalLayers.ToList();

		// try reading from cache
		var cache = new FileInfo(Path.Combine(_cacheDir.FullName, $"{cacheKey}.navmesh"));
		var checkpointFile = new FileInfo(Path.Combine(_cacheDir.FullName, $"{cacheKey}.navmesh.part"));
		var tempCache = new FileInfo(Path.Combine(_cacheDir.FullName, $"{cacheKey}.navmesh.tmp"));
		if (allowLoadFromCache && cache.Exists)
		{
			try
			{
				Log($"Loading cache: {cache.FullName}");
				using var stream = cache.OpenRead();
				using var reader = new BinaryReader(stream);
				var mesh = Navmesh.Deserialize(reader, expectedVersion);
				NavmeshCheckpoint.TryDelete(checkpointFile);
				customization.CustomizeMesh(mesh, layers);
				return mesh;
			}
			catch (Exception ex)
			{
				Log($"Failed to load cache: {ex}");
				NavmeshCheckpoint.TryDelete(cache);
			}
		}
		cancel.ThrowIfCancellationRequested();

		// cache doesn't exist or can't be used - build navmesh (resuming from checkpoint when allowed and compatible)
		var builder = new NavmeshBuilder(scene, customization, effectiveSettings, expectedVersion);
		cancel.ThrowIfCancellationRequested();

		using var checkpoint = NavmeshCheckpoint.OpenOrCreate(
			checkpointFile,
			expectedVersion,
			builder.NumTilesX,
			builder.NumTilesZ,
			builder.Navmesh.Volume != null,
			builder.Settings.NumTiles,
			builder.BoundsMin,
			builder.BoundsMax,
			allowResume: allowLoadFromCache);

		var totalTiles = Math.Max(1, builder.NumTilesX * builder.NumTilesZ);
		var completedTiles = checkpoint.CompletedCount;
		_loadTaskProgress = Math.Clamp(0.99f * completedTiles / totalTiles, 0f, 0.99f);

		builder.BuildTiles(() =>
		{
			var done = Interlocked.Increment(ref completedTiles);
			_loadTaskProgress = Math.Clamp(0.99f * done / totalTiles, 0f, 0.99f);
		}, cancel, checkpoint);

		// atomically write final cache and remove checkpoint
		try
		{
			Service.Log.Debug($"Writing cache: {cache.FullName}");
			using (var stream = tempCache.Open(FileMode.Create, FileAccess.Write, FileShare.None))
			using (var writer = new BinaryWriter(stream))
				builder.Navmesh.Serialize(writer);
			File.Move(tempCache.FullName, cache.FullName, overwrite: true);
			checkpoint.Delete();
		}
		catch
		{
			NavmeshCheckpoint.TryDelete(tempCache);
			throw;
		}
		customization.CustomizeMesh(builder.Navmesh, layers);
		_loadTaskProgress = 1f;
		return builder.Navmesh;
	}

	private void ExecuteWhenIdle(Action task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		_lastLoadQueryTask = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			task();
		}, token);
	}

	private void ExecuteWhenIdle(Func<CancellationToken, Task> task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		_lastLoadQueryTask = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			var t = task(token);
			await t.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			LogTaskError(t);
		}, token);
	}

	private Task<T> ExecuteWhenIdle<T>(Func<CancellationToken, Task<T>> task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		var res = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			var t = task(token);
			await ((Task)t).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			LogTaskError(t);
			return t.Result;
		}, token);
		_lastLoadQueryTask = res;
		return res;
	}

	private static void Log(string message) => Service.Log.Debug($"[NavmeshManager] [{Environment.CurrentManagedThreadId}] {message}");
	private static void LogInfo(string message) => Service.Log.Info($"[NavmeshManager] [{Environment.CurrentManagedThreadId}] {message}");
	private static void LogTaskError(Task task)
	{
		if (task.IsFaulted)
			Service.Log.Error($"[NavmeshManager] Task failed with error: {task.Exception}");
	}

	public void Prune(IEnumerable<Vector3> points)
	{
		if (Navmesh == null || Query == null)
			throw new InvalidOperationException("can't prune, mesh is missing");

		var startPolys = points.Select(pt => Query.FindNearestMeshPoly(pt));
		Log($"seeding from start polys: {string.Join(", ", startPolys.Select(p => p.ToString("X")))}");
		var reachablePolys = Query.FindReachableMeshPolys([.. startPolys]);

		var pruneCount = 0;
		for (var i = 0; i < Navmesh.Mesh.GetMaxTiles(); i++)
		{
			var t = Navmesh.Mesh.GetTile(i);
			if (t.data?.header == null)
				continue;

			var prBase = Navmesh.Mesh.GetPolyRefBase(t);
			for (var j = 0; j < t.data.header.polyCount; j++)
			{
				var pref = prBase | (uint)j;
				if (Navmesh.Mesh.GetPolyFlags(pref, out var fl).Failed())
				{
					Log($"failed to fetch flags for {pref:X}");
					continue;
				}
				if (reachablePolys.Contains(pref))
				{
					if (Navmesh.Mesh.SetPolyFlags(pref, fl & ~Navmesh.FLAG_UNREACHABLE).Failed())
						Log($"failed to set flags for {pref:X}");
				}
				else
				{
					pruneCount++;
					if (Navmesh.Mesh.SetPolyFlags(pref, fl | Navmesh.FLAG_UNREACHABLE).Failed())
						Log($"failed to set flags for {pref:X}");
				}
			}
		}

		Log($"pruned {pruneCount} unreachable polygons");
	}
}
