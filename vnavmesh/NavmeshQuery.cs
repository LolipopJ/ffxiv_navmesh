using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Navmesh.Movement;
using Navmesh.NavVolume;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace Navmesh;

public class NavmeshQuery
{
	private class IntersectQuery : IDtPolyQuery
	{
		public readonly List<long> Result = [];
		public void Process(DtMeshTile tile, DtPoly poly, long refs) => Result.Add(refs);
	}

	public class GoalRadiusHeuristic(float tolerance) : IDtQueryHeuristic
	{
		float IDtQueryHeuristic.GetCost(RcVec3f neighbourPos, RcVec3f endPos)
		{
			var dist = RcVec3f.Distance(neighbourPos, endPos) * DtDefaultQueryHeuristic.H_SCALE;
			return dist < tolerance ? -1 : dist;
		}
	}

	public class TeleportAwareFilter : IDtQueryFilter
	{
		private readonly DtQueryDefaultFilter _f = new();

		public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
		{
			var cst = _f.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);

			var costMulti = 10f;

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

	// rejects any polys that intersect a circle XZ. start/end must be outside or FindPath fails
	public class AvoidRadiusFilter(Vector3 center, float radius) : TeleportAwareFilter
	{
		private readonly float _cx = center.X;
		private readonly float _cz = center.Z;
		private readonly float _radius = radius;

		public override bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
		{
			if (poly.vertCount == 0)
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

			var distX = pcx - _cx;
			var distZ = pcz - _cz;
			var dist = MathF.Sqrt(distX * distX + distZ * distZ);
			// treat poly as a disc around its center
			return dist >= _radius + MathF.Sqrt(extentSq);
		}
	}

	// true if XZ seg passes closer to center than allowed since you may start from inside
	public static bool SegmentEntersAvoid(Vector3 from, Vector3 to, Vector3 center, float radius)
	{
		var abx = to.X - from.X;
		var abz = to.Z - from.Z;
		var lenSq = abx * abx + abz * abz;
		float t;
		if (lenSq < 1e-6f)
			t = 0;
		else
		{
			t = ((center.X - from.X) * abx + (center.Z - from.Z) * abz) / lenSq;
			t = Math.Clamp(t, 0f, 1f);
		}
		var dx = from.X + abx * t - center.X;
		var dz = from.Z + abz * t - center.Z;
		var fromDx = from.X - center.X;
		var fromDz = from.Z - center.Z;
		var minAllowedSq = MathF.Min(radius * radius, fromDx * fromDx + fromDz * fromDz);
		return dx * dx + dz * dz + 1e-3f < minAllowedSq;
	}

	public DtNavMeshQuery MeshQuery;
	public VoxelPathfind? VolumeQuery;
	private readonly IDtQueryFilter _filter = new DtQueryDefaultFilter();
	private readonly IDtQueryFilter _pathFilter = new TeleportAwareFilter();
	private readonly IDtQueryFilter _reachableFilter = new FloodFillAwareFilter();

	public List<long> LastPath => _lastPath;
	private List<long> _lastPath = [];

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

	private sealed class CorridorPenaltyFilter(IDtQueryFilter inner, HashSet<long> penalizedPolys, float penaltyMultiplier) : IDtQueryFilter
	{
		public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
		{
			var cst = inner.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);
			if (penalizedPolys.Contains(curRef) || (nextRef != 0 && penalizedPolys.Contains(nextRef)))
				return cst * penaltyMultiplier;
			return cst;
		}

		public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly) => inner.PassFilter(refs, tile, poly);
	}

	private readonly record struct GroundCandidate(List<Waypoint> Waypoints, List<long> Polys, float Length, HashSet<long> InteriorPolys);

	public List<Waypoint> PathfindMesh(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, IDtQueryFilter? filter = null, float routeToleranceRatio = 0f, Vector3? avoidCenter = null, float avoidRadius = 0)
		=> PathfindGroundRoute(from, to, useRaycast, useStringPulling, range, cancel, filter, routeToleranceRatio, avoidCenter, avoidRadius).Waypoints;

	public MacroRoute PathfindGroundRoute(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, IDtQueryFilter? filter = null, float routeToleranceRatio = 0f, Vector3? avoidCenter = null, float avoidRadius = 0)
	{
		filter ??= _pathFilter;
		var effectiveTo = to;
		var effectiveRange = range;
		if (routeToleranceRatio > 0f && range >= 1.0f && TryJitterGoalWithinTolerance(to, range, filter, avoidCenter, avoidRadius) is { } jitteredTo)
		{
			effectiveTo = jitteredTo;
			effectiveRange = 0f;
		}

		var basePath = PathfindMeshCore(from, effectiveTo, useRaycast, useStringPulling, effectiveRange, cancel, filter);
		var basePolys = new List<long>(_lastPath);
		var baseLen = ComputePathLengthXZ(basePath);

		if (routeToleranceRatio <= 0f || basePath.Count < 2 || baseLen < 12f || basePolys.Count < 4)
		{
			return new MacroRoute
			{
				Waypoints = basePath,
				CorridorPolys = basePolys,
				IsFlying = false,
				OriginalDestination = to,
				DestinationTolerance = range,
				BaselineLength = baseLen,
			};
		}

		var maxAllowedLen = baseLen * (1f + Math.Clamp(routeToleranceRatio, 0f, 0.25f));
		var baseProtected = ExtractProtectedAreas(basePath);
		var candidates = new List<GroundCandidate>(3)
		{
			new(basePath, basePolys, baseLen, ExtractInteriorPolys(basePolys)),
		};

		var penalized = new HashSet<long>(candidates[0].InteriorPolys);
		float[] penaltySteps = [1.8f, 2.6f];
		for (int round = 0; round < penaltySteps.Length && penalized.Count > 0; ++round)
		{
			cancel.ThrowIfCancellationRequested();
			var penaltyFilter = new CorridorPenaltyFilter(filter, penalized, penaltySteps[round]);
			// Disable any-angle shortcut during penalized A* so polygon weights can actually fork topology.
			var candPath = PathfindMeshCore(from, effectiveTo, false, useStringPulling, effectiveRange, cancel, penaltyFilter);
			if (candPath.Count < 2)
				break;

			var candPolys = new List<long>(_lastPath);
			var candLen = ComputePathLengthXZ(candPath);
			if (candLen > maxAllowedLen)
				continue;
			if (!SameProtectedAreas(baseProtected, ExtractProtectedAreas(candPath)))
				continue;

			var candInterior = ExtractInteriorPolys(candPolys);
			bool isDistinct = true;
			foreach (var existing in candidates)
			{
				if (ComputeOverlapRatio(existing.InteriorPolys, candInterior) >= 0.80f)
				{
					isDistinct = false;
					break;
				}
			}
			if (!isDistinct)
				continue;

			candidates.Add(new(candPath, candPolys, candLen, candInterior));
			foreach (var p in candInterior)
				penalized.Add(p);
		}

		var chosen = ChooseWeightedCandidate(candidates, baseLen);
		_lastPath = new List<long>(chosen.Polys);
		if (candidates.Count > 1)
			Service.Log.Debug($"[MacroRoute] Selected route len={chosen.Length:f1} (base={baseLen:f1}, tol={routeToleranceRatio * 100f:f0}%, candidates={candidates.Count})");

		return new MacroRoute
		{
			Waypoints = chosen.Waypoints,
			CorridorPolys = chosen.Polys,
			IsFlying = false,
			OriginalDestination = to,
			DestinationTolerance = range,
			BaselineLength = baseLen,
		};
	}

	private static GroundCandidate ChooseWeightedCandidate(List<GroundCandidate> candidates, float baseLen)
	{
		if (candidates.Count == 1 || baseLen <= 1e-4f)
			return candidates[0];

		double totalWeight = 0;
		Span<double> weights = stackalloc double[candidates.Count];
		for (int i = 0; i < candidates.Count; ++i)
		{
			var extraRatio = MathF.Max(0f, candidates[i].Length / baseLen - 1f);
			var w = Math.Exp(-8.0 * extraRatio);
			weights[i] = w;
			totalWeight += w;
		}

		var pick = Random.Shared.NextDouble() * totalWeight;
		for (int i = 0; i < candidates.Count; ++i)
		{
			pick -= weights[i];
			if (pick <= 0)
				return candidates[i];
		}
		return candidates[^1];
	}

	private HashSet<long> ExtractInteriorPolys(List<long> polys)
	{
		var result = new HashSet<long>();
		if (polys.Count < 4)
			return result;
		var margin = Math.Max(1, polys.Count / 6);
		for (int i = margin; i < polys.Count - margin; ++i)
		{
			var area = GetAreaId(polys[i]);
			if (area == Navmesh.AreaId.Default)
				result.Add(polys[i]);
		}
		return result;
	}

	private static float ComputeOverlapRatio(HashSet<long> a, HashSet<long> b)
	{
		var minCount = Math.Min(a.Count, b.Count);
		if (minCount == 0)
			return 1f;
		int shared = 0;
		foreach (var poly in a)
			if (b.Contains(poly))
				shared++;
		return (float)shared / minCount;
	}

	private static List<Navmesh.AreaId> ExtractProtectedAreas(List<Waypoint> path)
	{
		var res = new List<Navmesh.AreaId>();
		foreach (var wp in path)
			if (wp.Type is Navmesh.AreaId.Warp or Navmesh.AreaId.ClientPath or Navmesh.AreaId.ClientPathEnd)
				res.Add(wp.Type);
		return res;
	}

	private static bool SameProtectedAreas(List<Navmesh.AreaId> a, List<Navmesh.AreaId> b)
	{
		if (a.Count != b.Count)
			return false;
		for (int i = 0; i < a.Count; ++i)
			if (a[i] != b[i])
				return false;
		return true;
	}

	private List<Waypoint> PathfindMeshCore(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, IDtQueryFilter filter)
	{
		var startRef = FindNearestMeshPoly(from);
		var endRef = FindNearestMeshPoly(to);
		Service.Log.Debug($"[pathfind] poly {startRef:X} -> {endRef:X}");
		if (startRef == 0 || endRef == 0)
		{
			Service.Log.Error($"Failed to find a path from {from} ({startRef:X}) to {to} ({endRef:X}): failed to find polygon on a mesh");
			return [];
		}

		var timer = Timer.Create();
		_lastPath.Clear();
		var opt = new DtFindPathOption(range > 0 ? new GoalRadiusHeuristic(range) : DtDefaultQueryHeuristic.Default, useRaycast ? DtFindPathOptions.DT_FINDPATH_ANY_ANGLE : 0, useRaycast ? float.MaxValue : 0);
		MeshQuery.FindPath(startRef, endRef, from.SystemToRecast(), to.SystemToRecast(), filter, ref _lastPath, opt);
		if (_lastPath.Count == 0)
		{
			Service.Log.Error($"Failed to find a path from {from} ({startRef:X}) to {to} ({endRef:X}): failed to find path on mesh");
			return [];
		}
		Service.Log.Debug($"Pathfind took {timer.Value().TotalSeconds:f3}s: {string.Join(", ", _lastPath.Select(r => r.ToString("X")))}");

		var endPos = to.SystemToRecast();
		cancel.ThrowIfCancellationRequested();

		if (useStringPulling)
		{
			var straightPath = new List<DtStraightPath>();
			var success = MeshQuery.FindStraightPath(from.SystemToRecast(), endPos, _lastPath, ref straightPath, 1024, 0);
			if (success.Failed())
				Service.Log.Error($"Failed to find a path from {from} ({startRef:X}) to {to} ({endRef:X}): failed to find straight path ({success.Value:X})");
			var res = straightPath.Select(p => new Waypoint(p.pos.RecastToSystem(), GetAreaId(p.refs))).ToList();
			res.Add(new(endPos.RecastToSystem()));
			return res;
		}
		else
		{
			var res = _lastPath.Select(r => new Waypoint(MeshQuery.GetAttachedNavMesh().GetPolyCenter(r).RecastToSystem(), GetAreaId(r))).ToList();
			res.Add(new(endPos.RecastToSystem()));
			return res;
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
		DtRaycastHit hit = new() { path = [] };
		var status = MeshQuery.Raycast(startRef, snappedFromRc, to.SystemToRecast(), _reachableFilter, 0, ref hit, 0);
		if (!status.Succeeded() || hit.t < 1.0f)
			return false;
		// Detour Raycast is 2D XZ and ignores to.Y; verify the terminal polygon actually matches to's elevation
		if (hit.path.Count > 0)
		{
			var lastRef = hit.path[^1];
			if (MeshQuery.ClosestPointOnPoly(lastRef, to.SystemToRecast(), out var endOnPolyRc, out _).Failed())
				return false;
			var endOnPoly = endOnPolyRc.RecastToSystem();
			return MathF.Abs(endOnPoly.Y - to.Y) <= 1.5f && DistanceXZ(endOnPoly, to) <= 1.0f;
		}
		return MathF.Abs(snappedFrom.Y - to.Y) <= 1.5f;
	}

	public bool HasVolumeLineOfSight(Vector3 from, Vector3 to)
	{
		if (VolumeQuery == null)
			return false;
		var startVoxel = FindNearestVolumeVoxel(from);
		var endVoxel = FindNearestVolumeVoxel(to);
		if (startVoxel == VoxelMap.InvalidVoxel || endVoxel == VoxelMap.InvalidVoxel)
			return false;
		return VoxelSearch.LineOfSight(VolumeQuery.Volume, startVoxel, endVoxel, from, to);
	}

	internal static float DistanceXZ(Vector3 a, Vector3 b)
	{
		var dx = a.X - b.X;
		var dz = a.Z - b.Z;
		return MathF.Sqrt(dx * dx + dz * dz);
	}

	private static float ComputePathLengthXZ(List<Waypoint> path)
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
		var voxelPath = VolumeQuery.FindPath(startVoxel, endVoxel, from, to, useRaycast, false, cancel, avoidCenter, avoidRadius, allowPerturbation: allowPerturbation); // TODO: do we need intermediate points for string-pulling algo?
		if (voxelPath.Count == 0)
		{
			Service.Log.Error($"Failed to find a path from {from} ({startVoxel:X}) to {to} ({endVoxel:X}): failed to find path on volume");
			return [];
		}
		Service.Log.Debug($"Pathfind took {timer.Value().TotalSeconds:f3}s: {string.Join(", ", voxelPath.Select(r => $"{r.p} {r.voxel:X}"))}");

		// TODO: string-pulling support
		var res = voxelPath.Select(r => new Waypoint(r.p)).ToList();
		res.Add(new(to));
		return res;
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
		MeshQuery.QueryPolygons(p.SystemToRecast(), halfExtent.SystemToRecast(), allowUnreachable ? _filter : _reachableFilter, query);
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
			for (int i = nextTile.polyLinks[nextPoly.index]; i != DtNavMesh.DT_NULL_LINK; i = nextTile.links[i].next)
			{
				long neighbourRef = nextTile.links[i].refs;
				if (neighbourRef != 0)
					queue.Add(neighbourRef);
			}
		}

		return result;
	}
}