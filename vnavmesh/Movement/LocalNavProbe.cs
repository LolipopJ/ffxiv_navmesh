using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Navmesh.NavVolume;
using System;
using System.Numerics;

namespace Navmesh.Movement;

/// <summary>
/// Main-thread-only lightweight geometric probe over the active read-only navmesh.
/// Keeps its own DtNavMeshQuery so rolling heuristic checks never race with background queries.
/// </summary>
public sealed class LocalNavProbe
{
	private sealed class OrdinaryGround : NavmeshQuery.FloodFillAwareFilter
	{
		public override bool PassFilter(long refs, DtMeshTile tile, DtPoly poly)
			=> poly.GetArea() == (int)Navmesh.AreaId.Default && base.PassFilter(refs, tile, poly);
	}

	private readonly NavmeshQuery.FloodFillAwareFilter _reachableFilter;

	public LocalNavProbe(bool ordinaryOnly = false)
	{
		_reachableFilter = ordinaryOnly ? new OrdinaryGround() : new NavmeshQuery.FloodFillAwareFilter();
	}
	private readonly RcVec3f _snapExtent = new(1.5f, 2.5f, 1.5f);
	private Navmesh? _navmesh;
	private DtNavMeshQuery? _meshQuery;

	public bool HasMesh => _meshQuery != null && _navmesh != null;
	public bool HasVolume => _navmesh?.Volume != null;

	public void Bind(Navmesh? navmesh)
	{
		_navmesh = navmesh;
		_meshQuery = navmesh != null ? new DtNavMeshQuery(navmesh.Mesh) : null;
	}

	public bool HasClearGroundLos(Vector3 from, Vector3 to, float bodyRadius = 0.45f)
	{
		if (_meshQuery == null)
			return false;

		if (!RaycastGroundSegment(from, to))
			return false;

		var dx = to.X - from.X;
		var dz = to.Z - from.Z;
		var len = MathF.Sqrt(dx * dx + dz * dz);
		if (bodyRadius <= 0.05f || len <= 0.25f)
			return true;

		var sideOffset = MathF.Min(bodyRadius, len * 0.35f);
		var nx = -dz / len * sideOffset;
		var nz = dx / len * sideOffset;
		var off = new Vector3(nx, 0f, nz);

		return RaycastGroundSegment(from + off, to + off)
			&& RaycastGroundSegment(from - off, to - off);
	}

	private bool RaycastGroundSegment(Vector3 from, Vector3 to)
	{
		if (_meshQuery == null)
			return false;

		_meshQuery.FindNearestPoly(from.SystemToRecast(), _snapExtent, _reachableFilter, out var startRef, out var snappedFromRc, out _);
		if (startRef == 0)
			return false;

		var snappedFrom = snappedFromRc.RecastToSystem();
		if (_reachableFilter is OrdinaryGround && NavmeshQuery.DistanceXZ(snappedFrom, from) > 0.1f)
			return false;
		if (MathF.Abs(snappedFrom.Y - from.Y) > 2.0f)
			return false;

		return NavmeshQuery.RaycastReachesTarget(_meshQuery, startRef, snappedFromRc, to, _reachableFilter);
	}

	public bool HasClearVolumeLos(Vector3 from, Vector3 to)
	{
		var volume = _navmesh?.Volume;
		if (volume == null)
			return false;

		var startVoxel = VoxelSearch.FindNearestEmptyVoxel(volume, from, new(5f, 5f, 5f));
		var endVoxel = VoxelSearch.FindNearestEmptyVoxel(volume, to, new(5f, 5f, 5f));
		if (startVoxel == VoxelMap.InvalidVoxel || endVoxel == VoxelMap.InvalidVoxel)
			return false;

		return VoxelSearch.LineOfSight(volume, startVoxel, endVoxel, from, to);
	}

	public float GetWallClearance(Vector3 pos, float maxRadius = 6f)
	{
		if (_meshQuery == null)
			return 0f;

		_meshQuery.FindNearestPoly(pos.SystemToRecast(), _snapExtent, _reachableFilter, out var startRef, out var snappedRc, out _);
		if (startRef == 0)
			return 0f;

		var status = _meshQuery.FindDistanceToWall(startRef, snappedRc, maxRadius, _reachableFilter, out var hitDist, out _, out _);
		return status.Succeeded() ? hitDist : 0f;
	}

	public bool TrySnapGround(Vector3 pos, float halfExtentXZ, float halfExtentY, out Vector3 snapped)
	{
		snapped = pos;
		if (_meshQuery == null)
			return false;

		_meshQuery.FindNearestPoly(pos.SystemToRecast(), new(halfExtentXZ, halfExtentY, halfExtentXZ), _reachableFilter, out var polyRef, out var snappedRc, out _);
		if (polyRef == 0)
			return false;

		snapped = snappedRc.RecastToSystem();
		return true;
	}
}
