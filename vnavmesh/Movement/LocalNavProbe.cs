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

		DtRaycastHit hit = new() { path = [] };
		var status = _meshQuery.Raycast(startRef, snappedFromRc, to.SystemToRecast(), _reachableFilter, 0, ref hit, 0);
		if (!status.Succeeded() || hit.t < 1.0f)
			return false;

		// Detour Raycast is 2D XZ and ignores to.Y; verify the terminal polygon matches target elevation.
		if (hit.path.Count > 0)
		{
			var lastRef = hit.path[^1];
			if (_meshQuery.ClosestPointOnPoly(lastRef, to.SystemToRecast(), out var endOnPolyRc, out _).Failed())
				return false;
			var endOnPoly = endOnPolyRc.RecastToSystem();
			return MathF.Abs(endOnPoly.Y - to.Y) <= 1.5f && NavmeshQuery.DistanceXZ(endOnPoly, to) <= 1.0f;
		}

		return MathF.Abs(snappedFrom.Y - to.Y) <= 1.5f;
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

	public bool TrySamplePortal(long polyA, long polyB, float lateralU, out Vector3 point, out float portalWidth)
	{
		point = default;
		portalWidth = 0f;
		var mesh = _navmesh?.Mesh;
		if (mesh == null || polyA == 0 || polyB == 0)
			return false;

		if (mesh.GetTileAndPolyByRef(polyA, out var fromTile, out var fromPoly).Failed())
			return false;
		if (mesh.GetTileAndPolyByRef(polyB, out _, out var toPoly).Failed())
			return false;
		if (fromPoly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION || toPoly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
			return false;

		DtLink? link = null;
		for (int i = fromTile.polyLinks[fromPoly.index]; i != DtNavMesh.DT_NULL_LINK; i = fromTile.links[i].next)
		{
			if (fromTile.links[i].refs == polyB)
			{
				link = fromTile.links[i];
				break;
			}
		}
		if (link == null)
			return false;

		var v0 = fromPoly.verts[link.edge] * 3;
		var v1 = fromPoly.verts[(link.edge + 1) % fromPoly.vertCount] * 3;
		var left = new Vector3(fromTile.data.verts[v0], fromTile.data.verts[v0 + 1], fromTile.data.verts[v0 + 2]);
		var right = new Vector3(fromTile.data.verts[v1], fromTile.data.verts[v1 + 1], fromTile.data.verts[v1 + 2]);

		if (link.side != 0xff && (link.bmin != 0 || link.bmax != 255))
		{
			var s0 = link.bmin / 255f;
			var s1 = link.bmax / 255f;
			var p0 = Vector3.Lerp(left, right, s0);
			var p1 = Vector3.Lerp(left, right, s1);
			left = p0;
			right = p1;
		}

		portalWidth = NavmeshQuery.DistanceXZ(left, right);
		point = Vector3.Lerp(left, right, Math.Clamp(lateralU, 0f, 1f));
		return true;
	}
}
