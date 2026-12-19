using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Navmesh.Movement;
using Navmesh.NavVolume;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Navmesh;

public class NavmeshQuery
{
	private struct IntersectQuery : IDtPolyQuery
	{
		public readonly List<long> Result;
		public IntersectQuery() => Result = [];

		public void Process(DtMeshTile tile, ReadOnlySpan<int> polys, ReadOnlySpan<long> polyRefs, int count)
			=> Result.AddRange(polyRefs[..count]);
	}

	public class GoalRadiusHeuristic(float tolerance) : IDtQueryHeuristic
	{
		float IDtQueryHeuristic.GetCost(RcVec3f neighbourPos, RcVec3f endPos)
		{
			var dist = RcVec3f.Distance(neighbourPos, endPos);
			return dist <= tolerance ? -1 : dist * DtDefaultQueryHeuristic.H_SCALE;
		}
	}

	public class TeleportAwareFilter : IDtQueryFilter
	{
		internal const float GroundCost = 10f;
		private readonly DtQueryDefaultFilter _f = new();

		public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
		{
			var cst = _f.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);

			var costMulti = GroundCost;

			var curArea = (Navmesh.AreaId)curPoly.GetArea();
			var nextArea = (Navmesh.AreaId)(nextPoly?.GetArea() ?? 0);

			if ((curArea ^ nextArea) == Navmesh.AreaId.Endpoint)
				costMulti = curArea switch
				{
					Navmesh.AreaId.Warp => 1,
					Navmesh.AreaId.ClientPath => 3,
					Navmesh.AreaId.Shortcut => 8,
					_ => costMulti
				};

			return cst * costMulti;
		}

		public virtual bool PassFilter(long refs, DtMeshTile tile, DtPoly poly) => true;
	}

	public class FloodFillAwareFilter : TeleportAwareFilter
	{
		public override bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
		{
			return (poly.flags & Navmesh.FLAG_UNREACHABLE) == 0;
		}
	}

	// Conservative polygon filter for a second search when the ordinary route crosses the disc.
	private sealed class AvoidRadiusFilter(AvoidanceCircle circle, long startRef, long endRef) : TeleportAwareFilter
	{
		public override bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
		{
			if (refs == startRef || refs == endRef || poly.vertCount == 0)
				return true;

			float sumX = 0, sumZ = 0;
			for (int i = 0; i < poly.vertCount; ++i)
			{
				var vi = poly.verts[i] * 3;
				sumX += tile.data.verts[vi];
				sumZ += tile.data.verts[vi + 2];
			}
			var inv = 1f / poly.vertCount;
			var pcx = sumX * inv;
			var pcz = sumZ * inv;

			float extentSq = 0;
			for (int i = 0; i < poly.vertCount; ++i)
			{
				var vi = poly.verts[i] * 3;
				var dx = tile.data.verts[vi] - pcx;
				var dz = tile.data.verts[vi + 2] - pcz;
				extentSq = MathF.Max(extentSq, dx * dx + dz * dz);
			}

			var distX = pcx - circle.Center.X;
			var distZ = pcz - circle.Center.Z;
			return MathF.Sqrt(distX * distX + distZ * distZ) >= circle.Radius + MathF.Sqrt(extentSq);
		}
	}

	private static bool CrossesAvoidance(AvoidanceCircle circle, Vector3 from, List<Waypoint> path)
	{
		if (!circle.Active)
			return false;
		foreach (var point in path)
		{
			if (circle.Crosses(from, point.Position))
				return true;
			from = point.Position;
		}
		return false;
	}

	public DtNavMeshQuery MeshQuery;
	public VoxelPathfind? VolumeQuery;
	private readonly IDtQueryFilter _filter = new DtQueryDefaultFilter();
	private readonly IDtQueryFilter _pathFilter = new TeleportAwareFilter();
	private readonly IDtQueryFilter _reachableFilter = new FloodFillAwareFilter();

	public List<long> LastPath { get; } = [];

	public NavmeshQuery(Navmesh navmesh)
	{
		MeshQuery = new(navmesh.Mesh/*, s => Service.Log.Debug(s)*/);
		if (navmesh.Volume != null)
			VolumeQuery = new(navmesh.Volume);
	}

	private sealed class ReachableFilterWrapper(IDtQueryFilter inner) : IDtQueryFilter
	{
		public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
			=> inner.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);

		public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
			=> (poly.flags & Navmesh.FLAG_UNREACHABLE) == 0 && inner.PassFilter(refs, tile, poly);
	}

	private const int MinAltSearchIterations = 384;
	private const int MaxAltSearchIterations = 1024;

	public List<Waypoint> PathfindMesh(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, float routeToleranceRatio = 0f, Vector3? avoidCenter = null, float avoidRadius = 0)
		=> PathfindGroundRoute(from, to, useRaycast, useStringPulling, range, cancel, routeToleranceRatio, avoidCenter, avoidRadius).Waypoints;

	public MacroRoute PathfindGroundRoute(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, float routeToleranceRatio = 0f, Vector3? avoidCenter = null, float avoidRadius = 0)
	{
		cancel.ThrowIfCancellationRequested();
		var circle = new AvoidanceCircle(from, avoidCenter, avoidRadius);
		var startRef = FindNearestMeshPoly(from);
		var effectiveTo = to;
		if (routeToleranceRatio > 0 && range >= 1 && TryJitterGoalWithinTolerance(to, range, _pathFilter, avoidCenter, avoidRadius) is { } jittered)
			effectiveTo = jittered;

		var goalWasJittered = effectiveTo != to;
		var endRef = FindNearestMeshPoly(effectiveTo);
		IDtQueryFilter filter = _pathFilter;
		List<Waypoint> FindBasePath(out List<long> polys)
		{
			var tolerance = goalWasJittered ? 0 : range;
			filter = _pathFilter;
			var path = PathfindMeshCore(from, effectiveTo, startRef, endRef, useRaycast, useStringPulling, tolerance, cancel, filter, out polys);
			if (!CrossesAvoidance(circle, from, path))
				return path;

			filter = new AvoidRadiusFilter(circle, startRef, endRef);
			path = PathfindMeshCore(from, effectiveTo, startRef, endRef, useRaycast, useStringPulling, tolerance, cancel, filter, out polys);
			if (!CrossesAvoidance(circle, from, path))
				return path;
			polys.Clear();
			return [];
		}

		var basePath = FindBasePath(out var basePolys);
		if (basePath.Count == 0 && goalWasJittered)
		{
			goalWasJittered = false;
			effectiveTo = to;
			endRef = FindNearestMeshPoly(to);
			basePath = FindBasePath(out basePolys);
		}
		if (basePath.Count > 0)
			effectiveTo = basePath[^1].Position;
		var baseLen = ComputePathLengthXZ(basePath);
		var chosenPath = basePath;
		var chosenPolys = basePolys;
		var tolerance = Math.Clamp(routeToleranceRatio, 0f, 0.20f);
		// Direct lines get their variation from soft guides, without a second A*.
		if (tolerance > 0 && baseLen >= 20 && baseLen > DistanceXZ(from, effectiveTo) + 0.1f
			&& basePolys.Count >= 3 && basePolys[^1] == endRef)
		{
			var variety = tolerance / 0.20f;
			var budget = Math.Clamp(basePolys.Count * 8, MinAltSearchIterations, MaxAltSearchIterations);
			var attempts = baseLen >= 80 && variety >= 0.5f ? 2 : 1;
			var seed = Random.Shared.Next();
			var totalWeight = 1f; // baseline
			(float Wall, float Turns)? baselinePenalty = null;
			for (int i = 0; i < attempts && budget >= basePolys.Count; ++i)
			{
				var field = new SpatialCostFilter(filter, seed, reverse: i > 0);
				if (!TryPathfindSliced(from, effectiveTo, startRef, endRef, useStringPulling, cancel, field, ref budget, out var path, out var polys))
					break;

				var length = ComputePathLengthXZ(path);
				if (CrossesAvoidance(circle, from, path) || length > baseLen * (1 + tolerance) || path.SequenceEqual(basePath) || !SameProtectedAreas(basePath, path))
					continue;
				var difference = RouteDifference(basePath, baseLen, path, cancel);
				if (difference < 0.08f)
					continue;

				// Wall exposure cannot increase. Only a sustained split justifies extra turning.
				var original = baselinePenalty ??= GroundRoutePenalty(basePath, cancel);
				var candidate = GroundRoutePenalty(path, cancel);
				var extraTurns = MathF.Max(0, candidate.Turns - original.Turns);
				if (candidate.Wall > original.Wall || extraTurns > 1.5f * difference)
					continue;

				var detour = MathF.Max(0, length - baseLen) / (baseLen * tolerance);
				var weight = 8 * variety * difference / (1 + detour + extraTurns);
				totalWeight += weight;
				if (Random.Shared.NextSingle() * totalWeight < weight)
				{
					chosenPath = path;
					chosenPolys = polys;
				}
			}
		}

		// The debug renderer retains this list across queries. Each route owns its corridor.
		LastPath.Clear();
		LastPath.AddRange(chosenPolys);
		return new MacroRoute
		{
			Waypoints = chosenPath,
			CorridorPolys = chosenPolys,
			IsFlying = false,
			OriginalDestination = to,
			GoalWasJittered = goalWasJittered,
			DestinationTolerance = range,
			BaselineLength = baseLen,
		};
	}

	private (float Wall, float Turns) GroundRoutePenalty(List<Waypoint> path, CancellationToken cancel)
	{
		const float clearance = 1.5f;
		var wall = 0f;
		var turns = 0f;
		var previous = Vector2.Zero;
		for (int i = 1; i < path.Count; ++i)
		{
			cancel.ThrowIfCancellationRequested();
			var a = path[i - 1];
			var b = path[i];
			if (a.Type != Navmesh.AreaId.Default || b.Type is not (Navmesh.AreaId.Default or Navmesh.AreaId.None))
			{
				previous = Vector2.Zero;
				continue;
			}

			var delta = b.Position - a.Position;
			var direction = new Vector2(delta.X, delta.Z);
			var length = direction.Length();
			if (length < 0.01f)
				continue;
			direction /= length;
			if (previous != Vector2.Zero)
				turns += Vector2.Distance(previous, direction);
			previous = direction;

			// Bound wall queries on long straight segments. Weight by distance spent near walls.
			var samples = Math.Clamp((int)MathF.Ceiling(length / 4), 1, 8);
			for (int j = 0; j < samples; ++j)
			{
				var p = a.Position + delta * ((j + 0.5f) / samples);
				MeshQuery.FindNearestPoly(p.SystemToRecast(), new(1, 2, 1), _reachableFilter, out var poly, out var snapped, out _);
				if (poly == 0 || MeshQuery.FindDistanceToWall(poly, snapped, clearance, _reachableFilter, out var distance, out _, out _).Failed())
					distance = 0;
				wall += length / samples * (1 - distance / clearance);
			}
		}
		return (wall, turns);
	}

	private bool TryPathfindSliced(Vector3 from, Vector3 to, long startRef, long endRef, bool useStringPulling, CancellationToken cancel, SpatialCostFilter filter, ref int budget, out List<Waypoint> waypoints, out List<long> polys)
	{
		waypoints = [];
		polys = [];
		if (startRef == 0 || endRef == 0)
			return false;

		cancel.ThrowIfCancellationRequested();
		int capacity = budget;
		var initStatus = MeshQuery.InitSlicedFindPath(startRef, endRef, from.SystemToRecast(), to.SystemToRecast(), filter, new DtFindPathOption(filter, 0, 0f));
		if (initStatus.Failed())
			return false;

		DtStatus status;
		do
		{
			cancel.ThrowIfCancellationRequested();
			status = MeshQuery.UpdateSlicedFindPath(Math.Min(128, budget), out var used);
			budget -= used;
		}
		while (status.InProgress() && budget > 0);
		if (!status.Succeeded() || status.InProgress())
			return false;

		cancel.ThrowIfCancellationRequested();
		Span<long> path = stackalloc long[capacity];
		var finStatus = MeshQuery.FinalizeSlicedFindPath(path, out var count, path.Length);
		if (!finStatus.Succeeded() || finStatus.IsPartial() || finStatus.Has(DtStatus.DT_BUFFER_TOO_SMALL) || count == 0 || path[count - 1] != endRef)
			return false;

		polys.AddRange(path[..count]);
		waypoints = BuildWaypointsFromPolys(from, to, polys, useStringPulling, cancel);
		return waypoints.Count >= 2;
	}

	// Equal-distance samples keep the score independent of polygon and corner density.
	private static float RouteDifference(List<Waypoint> baseline, float length, List<Waypoint> path, CancellationToken cancel)
	{
		var margin = MathF.Min(10, length * 0.1f);
		var span = length - 2 * margin;
		var samples = Math.Clamp((int)MathF.Ceiling(span / 3), 8, 64);
		var separation = 0f;
		var shared = 0;
		var longest = 0;
		var segment = 1;
		var start = 0f;
		var len = DistanceXZ(baseline[0].Position, baseline[1].Position);
		for (int i = 0; i < samples; ++i)
		{
			cancel.ThrowIfCancellationRequested();
			var at = margin + (i + 0.5f) * span / samples;
			while (start + len < at)
			{
				start += len;
				++segment;
				len = DistanceXZ(baseline[segment - 1].Position, baseline[segment].Position);
			}
			var point = Vector3.Lerp(baseline[segment - 1].Position, baseline[segment].Position, (at - start) / len);
			var nearestSq = 64f;
			for (int j = 1; j < path.Count && nearestSq > 4; ++j)
			{
				var a = path[j - 1].Position;
				var ab = path[j].Position - a;
				var t = Math.Clamp(Vector3.Dot(point - a, ab) / MathF.Max(ab.LengthSquared(), 0.0001f), 0, 1);
				nearestSq = MathF.Min(nearestSq, Vector3.DistanceSquared(point, a + t * ab));
			}
			separation += MathF.Max(0, MathF.Sqrt(nearestSq) - 2) / 6;
			shared = nearestSq <= 4 ? shared + 1 : 0;
			longest = Math.Max(longest, shared);
		}
		return separation / samples * (1 - 0.5f * longest / samples);
	}

	private static bool SameProtectedAreas(List<Waypoint> a, List<Waypoint> b)
	{
		static bool Protected(Waypoint p) => p.Type is not (Navmesh.AreaId.Default or Navmesh.AreaId.None);
		return a.Where(Protected).SequenceEqual(b.Where(Protected));
	}

	private List<Waypoint> PathfindMeshCore(Vector3 from, Vector3 to, long startRef, long endRef, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, IDtQueryFilter filter, out List<long> polys)
	{
		polys = [];
		Service.Log.Debug($"[pathfind] poly {startRef:X} -> {endRef:X}");
		if (startRef == 0 || endRef == 0)
		{
			Service.Log.Error($"Failed to find a path from {from} ({startRef:X}) to {to} ({endRef:X}): failed to find polygon on a mesh");
			return [];
		}

		var timer = Timer.Create();
		var opt = new DtFindPathOption(range > 0 ? new GoalRadiusHeuristic(range) : DtDefaultQueryHeuristic.Default, useRaycast ? DtFindPathOptions.DT_FINDPATH_ANY_ANGLE : 0, useRaycast ? float.MaxValue : 0);
		for (int size = 256; ; size = checked(size * 2))
		{
			cancel.ThrowIfCancellationRequested();
			var path = ArrayPool<long>.Shared.Rent(size);
			try
			{
				var status = MeshQuery.FindPath(startRef, endRef, from.SystemToRecast(), to.SystemToRecast(), filter, opt, path, out var count, path.Length, out _);
				if (!status.Succeeded() || count == 0)
					return [];
				if (status.Has(DtStatus.DT_BUFFER_TOO_SMALL))
					continue;
				// A tolerance hit ends on the polygon before the candidate portal.
				var last = path[count - 1];
				if (FindNearestPointOnMeshPoly(to, last) is not { } reachable)
					return [];
				if (range > 0)
				{
					if (Vector3.Distance(reachable, to) > range)
						return [];
					to = reachable;
				}
				else if (status.IsPartial() || last != endRef || DistanceXZ(reachable, to) > 0.001f)
					return [];
				polys.AddRange(path.AsSpan(0, count));
				break;
			}
			finally
			{
				ArrayPool<long>.Shared.Return(path);
			}
		}
		Service.Log.Debug($"Pathfind took {timer.Value().TotalSeconds:f3}s: {string.Join(", ", polys.Select(r => r.ToString("X")))}");

		var waypoints = BuildWaypointsFromPolys(from, to, polys, useStringPulling, cancel);
		if (waypoints.Count == 0)
			polys.Clear();
		return waypoints;
	}

	private List<Waypoint> BuildWaypointsFromPolys(Vector3 from, Vector3 to, List<long> polys, bool useStringPulling, CancellationToken cancel)
	{
		cancel.ThrowIfCancellationRequested();
		if (!useStringPulling)
		{
			var res = polys.Select(r => new Waypoint(MeshQuery.GetAttachedNavMesh().GetPolyCenter(r).RecastToSystem(), GetAreaId(r))).ToList();
			res.Add(new(to));
			return res;
		}

		for (int size = 1024; ; size = checked(size * 2))
		{
			cancel.ThrowIfCancellationRequested();
			var straight = ArrayPool<DtStraightPath>.Shared.Rent(size);
			try
			{
				var status = MeshQuery.FindStraightPath(from.SystemToRecast(), to.SystemToRecast(), CollectionsMarshal.AsSpan(polys), polys.Count, straight, out var count, straight.Length, 0);
				if (!status.Succeeded() || status.IsPartial() || count == 0)
					return [];
				if (status.Has(DtStatus.DT_BUFFER_TOO_SMALL))
					continue;
				if ((straight[count - 1].flags & DtStraightPathFlags.DT_STRAIGHTPATH_END) == 0 || DistanceXZ(straight[count - 1].pos.RecastToSystem(), to) > 0.001f)
					return [];

				var res = new List<Waypoint>(count + 1);
				foreach (var point in straight.AsSpan(0, count))
					res.Add(new(point.pos.RecastToSystem(), GetAreaId(point.refs)));
				res.Add(new(to));
				return res;
			}
			finally
			{
				ArrayPool<DtStraightPath>.Shared.Return(straight);
			}
		}
	}

	private Vector3? TryJitterGoalWithinTolerance(Vector3 to, float range, IDtQueryFilter filter, Vector3? avoidCenter, float avoidRadius)
	{
		var toRef = FindNearestMeshPoly(to, 2f, 3f, allowUnreachable: false);
		if (toRef == 0)
			return null;

		var maxR = MathF.Min(range * 0.75f, range - 0.25f);
		var minR = MathF.Max(0.25f, range * 0.2f);
		if (maxR < minR)
			return null;
		var sampleFilter = new ReachableFilterWrapper(filter);
		var rcRand = new RcRand(Random.Shared.Next());

		for (int attempt = 0; attempt < 5; ++attempt)
		{
			var status = MeshQuery.FindRandomPointWithinCircle(toRef, to.SystemToRecast(), maxR, sampleFilter, rcRand, out _, out var candidateRc);
			if (status.Failed())
				continue;

			var candidate = candidateRc.RecastToSystem();
			var dist3D = Vector3.Distance(to, candidate);
			if (dist3D < minR || dist3D > maxR)
				continue;
			if (MathF.Abs(candidate.Y - to.Y) > 2.5f)
				continue;
			if (avoidRadius > 0 && avoidCenter is { } ac && DistanceXZ(candidate, ac) < avoidRadius + 0.5f)
				continue;
			if (!HasMeshLineOfSight(candidate, to))
				continue;
			return candidate;
		}
		return null;
	}

	public bool HasMeshLineOfSight(Vector3 from, Vector3 to)
	{
		MeshQuery.FindNearestPoly(from.SystemToRecast(), new(1.5f, 2.5f, 1.5f), _reachableFilter, out var startRef, out var snappedFromRc, out _);
		if (startRef == 0)
			return false;
		var snappedFrom = snappedFromRc.RecastToSystem();
		if (MathF.Abs(snappedFrom.Y - from.Y) > 2.0f)
			return false;
		return RaycastReachesTarget(MeshQuery, startRef, snappedFromRc, to, _reachableFilter);
	}

	internal static bool RaycastReachesTarget(DtNavMeshQuery query, long startRef, RcVec3f snappedFrom, Vector3 to, IDtQueryFilter filter)
	{
		var target = to.SystemToRecast();
		for (int size = 32; ; size = checked(size * 2))
		{
			var path = ArrayPool<long>.Shared.Rent(size);
			try
			{
				var hit = new DtRaycastHit { path = path, maxPath = path.Length };
				var status = query.Raycast(startRef, snappedFrom, target, filter, 0, ref hit, 0);
				if (status.Failed())
					return false;
				if (status.Has(DtStatus.DT_BUFFER_TOO_SMALL))
					continue;
				if (!status.Succeeded() || status.IsPartial() || hit.t < 1 || hit.pathCount == 0)
					return false;
				if (query.ClosestPointOnPoly(path[hit.pathCount - 1], target, out var projected, out _).Failed())
					return false;

				var end = projected.RecastToSystem();
				return MathF.Abs(end.Y - to.Y) <= 1.5f && DistanceXZ(end, to) <= 1.0f;
			}
			finally
			{
				ArrayPool<long>.Shared.Return(path);
			}
		}
	}

	internal static float DistanceXZ(Vector3 a, Vector3 b)
	{
		var dx = a.X - b.X;
		var dz = a.Z - b.Z;
		return MathF.Sqrt(dx * dx + dz * dz);
	}

	internal static float ComputePathLengthXZ(List<Waypoint> path)
	{
		float total = 0f;
		for (int i = 1; i < path.Count; ++i)
			total += DistanceXZ(path[i - 1].Position, path[i].Position);
		return total;
	}

	private Navmesh.AreaId GetAreaId(long refs)
	{
		MeshQuery.GetAttachedNavMesh().GetPolyArea(refs, out var area);
		return (Navmesh.AreaId)area;
	}

	public List<Waypoint> PathfindVolume(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, CancellationToken cancel, Vector3? avoidCenter = null, float avoidRadius = 0, bool allowPerturbation = false)
	{
		if (VolumeQuery == null)
		{
			Service.Log.Error($"Nav volume was not built");
			return [];
		}

		var startVoxel = FindNearestVolumeVoxel(from);
		var endVoxel = FindNearestVolumeVoxel(to);
		Service.Log.Debug($"[pathfind] voxel {startVoxel:X} -> {endVoxel:X}");
		if (startVoxel == VoxelMap.InvalidVoxel || endVoxel == VoxelMap.InvalidVoxel)
		{
			Service.Log.Error($"Failed to find a path from {from} ({startVoxel:X}) to {to} ({endVoxel:X}): failed to find empty voxel");
			return [];
		}

		var timer = Timer.Create();
		var voxelPath = VolumeQuery.FindPath(startVoxel, endVoxel, from, to, useRaycast, false, cancel, avoidCenter, avoidRadius, allowPerturbation: allowPerturbation);
		var stats = $"{timer.Value().TotalMilliseconds:f2} ms, {VolumeQuery.ExpandedNodes} nodes expanded, {VolumeQuery.Raycasts} raycasts";
		if (voxelPath.Count == 0)
		{
			var reason = VolumeQuery.HitSearchLimit ? "search budget exhausted" : "no clear flight route";
			Service.Log.Error($"Failed to find a path from {from} ({startVoxel:X}) to {to} ({endVoxel:X}): {reason} ({stats})");
			return [];
		}
		Service.Log.Debug($"Pathfind took {stats}: {string.Join(", ", voxelPath.Select(r => $"{r.p} {r.voxel:X}"))}");

		return voxelPath.Select(r => new Waypoint(r.p)).ToList();
	}

	public bool IsPointOnMesh(Vector3 p, float halfExtentY = 5, bool allowUnreachable = true)
	{
		MeshQuery.FindNearestPoly(p.SystemToRecast(), new(0, halfExtentY, 0), allowUnreachable ? _filter : _reachableFilter, out _, out _, out var isOverPoly);
		return isOverPoly;
	}

	// returns 0 if not found, otherwise polygon ref
	public long FindNearestMeshPoly(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5, bool allowUnreachable = true)
	{
		MeshQuery.FindNearestPoly(p.SystemToRecast(), new(halfExtentXZ, halfExtentY, halfExtentXZ), allowUnreachable ? _filter : _reachableFilter, out var nearestRef, out _, out _);
		return nearestRef;
	}

	public List<long> FindIntersectingMeshPolys(Vector3 p, Vector3 halfExtent, bool allowUnreachable = true)
	{
		IntersectQuery query = new();
		MeshQuery.QueryPolygons(p.SystemToRecast(), halfExtent.SystemToRecast(), allowUnreachable ? _filter : _reachableFilter, ref query);
		return query.Result;
	}

	public Vector3? FindNearestPointOnMeshPoly(Vector3 p, long poly) => MeshQuery.ClosestPointOnPoly(poly, p.SystemToRecast(), out var closest, out _).Succeeded() ? closest.RecastToSystem() : null;

	public Vector3? FindNearestPointOnMesh(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5, bool allowUnreachable = true) => FindNearestPointOnMeshPoly(p, FindNearestMeshPoly(p, halfExtentXZ, halfExtentY, allowUnreachable));

	// finds the point on the mesh within specified x/z tolerance and with largest Y that is still smaller than p.Y
	public Vector3? FindPointOnFloor(Vector3 p, float halfExtentXZ = 5, bool allowUnreachable = true)
	{
		IEnumerable<long> polys = FindIntersectingMeshPolys(p, new(halfExtentXZ, 2048, halfExtentXZ), allowUnreachable);
		return polys.Select(poly => FindNearestPointOnMeshPoly(p, poly)).Where(pt => pt != null && pt.Value.Y <= p.Y).MaxBy(pt => pt!.Value.Y);
	}

	// returns VoxelMap.InvalidVoxel if not found, otherwise voxel index
	public ulong FindNearestVolumeVoxel(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5) => VolumeQuery != null ? VoxelSearch.FindNearestEmptyVoxel(VolumeQuery.Volume, p, new(halfExtentXZ, halfExtentY, halfExtentXZ)) : VoxelMap.InvalidVoxel;

	// collect all mesh polygons reachable from specified polygon
	public HashSet<long> FindReachableMeshPolys(params long[] starting)
	{
		HashSet<long> result = [];

		List<long> queue = [.. starting];
		queue.RemoveAll(s => s == 0);

		while (queue.Count > 0)
		{
			var next = queue[^1];
			queue.RemoveAt(queue.Count - 1);

			if (!result.Add(next))
				continue; // already visited

			MeshQuery.GetAttachedNavMesh().GetTileAndPolyByRefUnsafe(next, out var nextTile, out var nextPoly);
			for (int i = nextPoly.firstLink; i != DtDetour.DT_NULL_LINK; i = nextTile.links[i].next)
			{
				long neighbourRef = nextTile.links[i].refs;
				if (neighbourRef != 0)
					queue.Add(neighbourRef);
			}
		}

		return result;
	}
}
