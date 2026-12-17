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
		private const float NoiseWavelength = 20f;
		private readonly DtQueryDefaultFilter _f = new();
		private readonly int _costNoiseSeed;
		private readonly float _costNoiseStrength;
		private readonly float _noiseOffsetX;
		private readonly float _noiseOffsetZ;

		public TeleportAwareFilter(int costNoiseSeed = 0, float costNoiseStrength = 0f)
		{
			_costNoiseSeed = costNoiseSeed;
			_costNoiseStrength = costNoiseStrength > 0f ? costNoiseStrength : 0f;
			_noiseOffsetX = HashCell(costNoiseSeed, 17, 31) * 256f;
			_noiseOffsetZ = HashCell(costNoiseSeed, 53, 97) * 256f;
		}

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

			if (_costNoiseStrength > 0f)
			{
				var mx = (pa.X + pb.X) * 0.5f;
				var mz = (pa.Z + pb.Z) * 0.5f;
				costMulti *= 1f + SpatialCostNoise(mx, mz) * _costNoiseStrength;
			}

			return cst * costMulti;
		}

		// Deterministic 2D low-frequency value noise in [0, 1] so adjacent polygons vary smoothly per query
		private float SpatialCostNoise(float x, float z)
		{
			var sx = (x + _noiseOffsetX) / NoiseWavelength;
			var sz = (z + _noiseOffsetZ) / NoiseWavelength;
			var ix = (int)MathF.Floor(sx);
			var iz = (int)MathF.Floor(sz);
			var fx = sx - ix;
			var fz = sz - iz;
			var ux = fx * fx * (3f - 2f * fx);
			var uz = fz * fz * (3f - 2f * fz);
			var n00 = HashCell(_costNoiseSeed, ix, iz);
			var n10 = HashCell(_costNoiseSeed, ix + 1, iz);
			var n01 = HashCell(_costNoiseSeed, ix, iz + 1);
			var n11 = HashCell(_costNoiseSeed, ix + 1, iz + 1);
			var nx0 = n00 + (n10 - n00) * ux;
			var nx1 = n01 + (n11 - n01) * ux;
			return nx0 + (nx1 - nx0) * uz;
		}

		private static float HashCell(int seed, int x, int z)
		{
			ulong h = ((ulong)(uint)seed * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)x * 0xBF58476D1CE4E5B9UL) ^ ((ulong)(uint)z * 0x94D049BB133111EBUL);
			h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
			h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
			h ^= h >> 31;
			return (h >> 40) * (1f / (1 << 24));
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
	public class AvoidRadiusFilter(Vector3 center, float radius, int costNoiseSeed = 0, float costNoiseStrength = 0f) : TeleportAwareFilter(costNoiseSeed, costNoiseStrength)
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

	public List<Waypoint> PathfindMesh(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, IDtQueryFilter? filter = null, bool allowPerturbation = false, bool disableAnyAngleForNoise = false, Vector3? avoidCenter = null, float avoidRadius = 0, int preferredSide = 0)
	{
		filter ??= _pathFilter;
		var effectiveUseRaycast = useRaycast && !disableAnyAngleForNoise;
		var effectiveTo = to;
		var effectiveRange = range;
		var hasGroundRandomization = Service.Config.EnableGroundCostNoise || Service.Config.EnableGroundWaypointOffset || Service.Config.EnableGroundCornerClearance;
		if (allowPerturbation && hasGroundRandomization && range >= 1.0f && TryJitterGoalWithinTolerance(to, range, filter, avoidCenter, avoidRadius) is { } jitteredTo)
		{
			effectiveTo = jitteredTo;
			effectiveRange = 0f;
		}

		var path = PathfindMeshCore(from, effectiveTo, effectiveUseRaycast, useStringPulling, effectiveRange, cancel, filter);
		if (allowPerturbation && path.Count >= 2 && Service.Config.EnableGroundWaypointOffset)
			path = TryApplyWaypointOffset(from, effectiveTo, path, effectiveUseRaycast, useStringPulling, effectiveRange, cancel, filter, avoidCenter, avoidRadius, preferredSide);
		if (allowPerturbation && path.Count >= 3 && Service.Config.EnableGroundCornerClearance)
			TryApplyCornerClearance(path, cancel, avoidCenter, avoidRadius);
		return path;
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

		// In case of partial path, make sure the end point is clamped to the last polygon.
		var endPos = to.SystemToRecast();
		//if (polysPath.Last() != endRef)
		//    if (MeshQuery.ClosestPointOnPoly(polysPath.Last(), endPos, out var closest, out _).Succeeded())
		//        endPos = closest;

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

	private const float WaypointOffsetChance = 0.85f;
	private const float WaypointOffsetMinPathDistance = 8.0f;
	private const float WaypointOffsetMaxLookahead = 40.0f;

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

	private List<Waypoint> TryApplyWaypointOffset(Vector3 from, Vector3 to, List<Waypoint> basePath, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, IDtQueryFilter filter, Vector3? avoidCenter, float avoidRadius, int preferredSide)
	{
		if (Random.Shared.NextSingle() > WaypointOffsetChance)
			return basePath;

		var prefixLength = ComputeDefaultPrefixLengthXZ(basePath, out var prefixCount);
		if (prefixCount < 2 || prefixLength < WaypointOffsetMinPathDistance)
			return basePath;

		var maxTargetDist = MathF.Min(prefixLength * 0.65f, WaypointOffsetMaxLookahead);
		var minTargetDist = MathF.Max(3f, MathF.Min(prefixLength * 0.25f, maxTargetDist * 0.5f));
		if (maxTargetDist <= minTargetDist)
			return basePath;

		var targetDist = minTargetDist + Random.Shared.NextSingle() * (maxTargetDist - minTargetDist);
		var anchor = SamplePointAndTangentAlongPathXZ(basePath, prefixCount, targetDist, out var tangentXZ);

		var maxRadius = Service.Config.GroundWaypointOffsetRadius;
		var minRadius = MathF.Max(0.2f, maxRadius * 0.4f);

		var anchorRef = FindNearestMeshPoly(anchor, 2f, 3f, allowUnreachable: false);
		if (anchorRef == 0)
			return basePath;

		var side = preferredSide != 0 ? Math.Sign(preferredSide) : (Random.Shared.Next(2) == 0 ? -1 : 1);
		var rightXZ = new Vector2(-tangentXZ.Y, tangentXZ.X) * side;
		var fromToAnchor = NormalizeXZ(anchor - from);

		var sampleFilter = new ReachableFilterWrapper(filter);
		var rcRand = new RcRand(Random.Shared.Next());
		Vector3? relayPos = null;

		for (int attempt = 0; attempt < 10; ++attempt)
		{
			cancel.ThrowIfCancellationRequested();
			var status = MeshQuery.FindRandomPointWithinCircle(anchorRef, anchor.SystemToRecast(), maxRadius, sampleFilter, rcRand, out _, out var candidateRc);
			if (status.Failed())
				continue;

			var candidate = candidateRc.RecastToSystem();
			var offsetDist = DistanceXZ(anchor, candidate);
			if (offsetDist < minRadius || offsetDist > maxRadius + 0.25f)
				continue;
			if (MathF.Abs(candidate.Y - anchor.Y) > 2.5f)
				continue;
			if (DistanceXZ(from, candidate) < 2f || DistanceXZ(candidate, to) < MathF.Max(range + 1f, 2f))
				continue;

			var offsetXZ = new Vector2(candidate.X - anchor.X, candidate.Z - anchor.Z);
			if (Vector2.Dot(offsetXZ, rightXZ) < 0.2f * offsetDist)
				continue;

			var fromToCand = NormalizeXZ(candidate - from);
			if (fromToAnchor != default && Vector2.Dot(fromToCand, fromToAnchor) < 0.5f)
				continue;

			if (avoidRadius > 0 && avoidCenter is { } ac && (SegmentEntersAvoid(from, candidate, ac, avoidRadius) || SegmentEntersAvoid(candidate, to, ac, avoidRadius)))
				continue;

			relayPos = candidate;
			break;
		}

		if (relayPos is not { } relay)
			return basePath;

		var basePolys = new List<long>(_lastPath);
		var leg1 = PathfindMeshCore(from, relay, useRaycast, useStringPulling, 0f, cancel, filter);
		if (leg1.Count == 0)
		{
			_lastPath = basePolys;
			return basePath;
		}
		var leg1Polys = new List<long>(_lastPath);

		var leg2 = PathfindMeshCore(relay, to, useRaycast, useStringPulling, range, cancel, filter);
		if (leg2.Count == 0)
		{
			_lastPath = basePolys;
			return basePath;
		}

		var baseLen = ComputePathLengthXZ(basePath);
		var combinedLen = ComputePathLengthXZ(leg1) + ComputePathLengthXZ(leg2);
		if (combinedLen > baseLen * 1.30f + maxRadius * 2f)
		{
			_lastPath = basePolys;
			return basePath;
		}

		var mergedPolys = new List<long>(leg1Polys.Count + _lastPath.Count);
		mergedPolys.AddRange(leg1Polys);
		var polyStart = mergedPolys.Count > 0 && _lastPath.Count > 0 && mergedPolys[^1] == _lastPath[0] ? 1 : 0;
		for (int i = polyStart; i < _lastPath.Count; ++i)
			mergedPolys.Add(_lastPath[i]);
		_lastPath = mergedPolys;

		var merged = new List<Waypoint>(leg1.Count + leg2.Count);
		merged.AddRange(leg1);
		var wpStart = leg2.Count > 1 && Vector3.Distance(leg1[^1].Position, leg2[0].Position) < 0.5f ? 1 : 0;
		for (int i = wpStart; i < leg2.Count; ++i)
			merged.Add(leg2[i]);

		Service.Log.Debug($"[GroundOffset] Applied relay {relay:f2} (side={side}, anchor={anchor:f2}, baseLen={baseLen:f1}, newLen={combinedLen:f1})");
		return merged;
	}

	private void TryApplyCornerClearance(List<Waypoint> path, CancellationToken cancel, Vector3? avoidCenter, float avoidRadius)
	{
		var maxClearance = Service.Config.GroundCornerClearanceMax;
		if (maxClearance < 0.2f)
			return;

		for (int i = 1; i < path.Count - 1; ++i)
		{
			cancel.ThrowIfCancellationRequested();
			if (path[i - 1].Type != Navmesh.AreaId.Default || path[i].Type != Navmesh.AreaId.Default || path[i + 1].Type != Navmesh.AreaId.Default)
				continue;

			var prev = path[i - 1].Position;
			var cur = path[i].Position;
			var next = path[i + 1].Position;
			var inDir = NormalizeXZ(cur - prev);
			var outDir = NormalizeXZ(next - cur);
			if (inDir == default || outDir == default)
				continue;

			// Only offset meaningful turns (> ~10 deg)
			if (Vector2.Dot(inDir, outDir) > 0.985f)
				continue;

			var outward = inDir - outDir;
			var outwardLen = outward.Length();
			if (outwardLen < 1e-3f)
				continue;
			outward /= outwardLen;

			var minDist = MathF.Min(0.25f, maxClearance * 0.5f);
			var desiredDist = minDist + Random.Shared.NextSingle() * (maxClearance - minDist);

			for (int attempt = 0; attempt < 2; ++attempt)
			{
				var d = attempt == 0 ? desiredDist : desiredDist * 0.5f;
				var probe = new Vector3(cur.X + outward.X * d, cur.Y, cur.Z + outward.Y * d);
				MeshQuery.FindNearestPoly(probe.SystemToRecast(), new(0.5f, 1.5f, 0.5f), _reachableFilter, out var polyRef, out var snappedRc, out _);
				if (polyRef == 0)
					continue;

				var snapped = snappedRc.RecastToSystem();
				if (MathF.Abs(snapped.Y - cur.Y) > 1.0f || DistanceXZ(cur, snapped) < 0.15f)
					continue;
				if (avoidRadius > 0 && avoidCenter is { } ac && (SegmentEntersAvoid(prev, snapped, ac, avoidRadius) || SegmentEntersAvoid(snapped, next, ac, avoidRadius)))
					continue;
				if (!HasMeshLineOfSight(prev, snapped) || !HasMeshLineOfSight(snapped, next))
					continue;

				path[i] = new Waypoint(snapped, path[i].Type);
				break;
			}
		}
	}

	private static Vector2 NormalizeXZ(Vector3 v)
	{
		var v2 = new Vector2(v.X, v.Z);
		var len = v2.Length();
		return len > 1e-4f ? v2 / len : default;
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

	private static float ComputeDefaultPrefixLengthXZ(List<Waypoint> path, out int count)
	{
		float total = 0f;
		count = 0;
		if (path.Count == 0 || path[0].Type != Navmesh.AreaId.Default)
			return 0f;
		count = 1;
		for (int i = 1; i < path.Count; ++i)
		{
			if (path[i].Type != Navmesh.AreaId.Default)
				break;
			total += DistanceXZ(path[i - 1].Position, path[i].Position);
			count = i + 1;
		}
		return total;
	}

	private static Vector3 SamplePointAndTangentAlongPathXZ(List<Waypoint> path, int count, float targetDist, out Vector2 tangentXZ)
	{
		float accum = 0f;
		for (int i = 1; i < count; ++i)
		{
			var segLen = DistanceXZ(path[i - 1].Position, path[i].Position);
			if (accum + segLen >= targetDist && segLen > 1e-4f)
			{
				var t = (targetDist - accum) / segLen;
				tangentXZ = NormalizeXZ(path[i].Position - path[i - 1].Position);
				return Vector3.Lerp(path[i - 1].Position, path[i].Position, t);
			}
			accum += segLen;
		}
		tangentXZ = count >= 2 ? NormalizeXZ(path[count - 1].Position - path[count - 2].Position) : Vector2.UnitX;
		return path[count - 1].Position;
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
