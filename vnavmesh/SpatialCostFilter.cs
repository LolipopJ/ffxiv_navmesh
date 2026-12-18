using DotRecast.Core.Numerics;
using DotRecast.Detour;
using System;

namespace Navmesh;

// A single continuous cost field per search, independent of polygon size and visit order.
internal sealed class SpatialCostFilter(IDtQueryFilter inner, int seed, bool reverse) : IDtQueryFilter, IDtQueryHeuristic
{
	public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly) => inner.PassFilter(refs, tile, poly);

	public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile, DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
	{
		var cost = inner.GetCost(pa, pb, prevRef, prevTile, prevPoly, curRef, curTile, curPoly, nextRef, nextTile, nextPoly);
		if (curPoly.GetArea() != (int)Navmesh.AreaId.Default)
			return cost;

		var x = (pa.X + pb.X) * 0.5f;
		var z = (pa.Z + pb.Z) * 0.5f;
		var noise = 0.65f * Sample(x / 96, z / 96) + 0.35f * Sample(x / 32, z / 32);
		// Search broadly even for small detour budgets. A second pass favours the opposite regions.
		return cost * (1 + 1.5f * (reverse ? 1 - noise : noise));
	}

	// Match ordinary ground costs for the bounded alternate search. Special links
	// may cost less, so only the unmodified baseline is used as the length reference.
	float IDtQueryHeuristic.GetCost(RcVec3f pos, RcVec3f end)
		=> DtDefaultQueryHeuristic.Default.GetCost(pos, end) * (inner is NavmeshQuery.TeleportAwareFilter ? NavmeshQuery.TeleportAwareFilter.GroundCost : 1f);

	private float Sample(float x, float z)
	{
		var ix = (int)MathF.Floor(x);
		var iz = (int)MathF.Floor(z);
		var a = float.Lerp(Value(ix, iz), Value(ix + 1, iz), x - ix);
		var b = float.Lerp(Value(ix, iz + 1), Value(ix + 1, iz + 1), x - ix);
		return float.Lerp(a, b, z - iz);
	}

	private float Value(int x, int z) => (uint)HashCode.Combine(seed, x, z) / (float)uint.MaxValue;
}
