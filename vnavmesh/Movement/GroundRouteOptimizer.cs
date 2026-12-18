using System;
using System.Numerics;
using System.Threading;
using static global::Navmesh.NavmeshQuery;

namespace Navmesh.Movement;

internal static class GroundRouteOptimizer
{
	private const float MinGuideLength = 40;

	internal static void Optimize(MacroRoute route, Navmesh mesh, float amount, float variety, CancellationToken cancel)
	{
		var path = route.Waypoints;
		var guide = variety > 0 && route.BaselineLength >= MinGuideLength;
		if (path.Count < 2 || (amount <= 0 && !guide))
			return;

		// Detour emits a zero-ref end marker before the explicit destination.
		// Strip it while editing segments, then restore it so IPC consumers see the same contract.
		Waypoint? endMarker = null;
		if (path[^2].Type == Navmesh.AreaId.None && path[^2].Position == path[^1].Position)
		{
			endMarker = path[^2];
			path.RemoveAt(path.Count - 2);
		}

		try
		{
			var probe = new LocalNavProbe(ordinaryOnly: true);
			probe.Bind(mesh);
			if (amount > 0)
				SmoothCorners(route, probe, amount, variety, cancel);
			if (guide)
				AddGuides(route, probe, variety, cancel);
		}
		finally
		{
			if (endMarker is { } marker)
				path.Insert(path.Count - 1, marker);
		}
	}

	// A shallow bend on an open leg must fit the remaining route budget on its own.
	private static void AddGuides(MacroRoute route, LocalNavProbe probe, float variety, CancellationToken cancel)
	{
		var path = route.Waypoints;
		var remaining = route.BaselineLength * (1 + variety) - ComputePathLengthXZ(path);
		var side = Random.Shared.Next(2) == 0 ? -1 : 1;
		var attempts = 0;
		const float clearance = 1.5f;
		for (int i = 0; i + 1 < path.Count && attempts < 3 && remaining > 0; ++i)
		{
			var a = path[i];
			var b = path[i + 1];
			if (a.Type != Navmesh.AreaId.Default || b.Type != Navmesh.AreaId.Default || a.BypassClearance > 0 || b.BypassClearance > 0)
				continue;

			var delta = b.Position - a.Position;
			var length = DistanceXZ(a.Position, b.Position);
			if (length < MinGuideLength)
				continue;

			cancel.ThrowIfCancellationRequested();
			++attempts;
			var middle = Vector3.Lerp(a.Position, b.Position, 0.4f + 0.2f * Random.Shared.NextSingle());
			var offset = MathF.Min(12, length * 0.10f) * (variety / 0.20f) * (0.6f + 0.4f * Random.Shared.NextSingle());
			if (offset < 1.5f)
				continue;
			var point = middle + new Vector3(-delta.Z, 0, delta.X) * (side * offset / length);
			if (!probe.TrySnapGround(point, 0.1f, 1, out point))
				continue;
			if (i > 0 && SharpensTurn(path[i - 1].Position - a.Position, delta, point - a.Position) ||
				i + 2 < path.Count && SharpensTurn(path[i + 2].Position - b.Position, -delta, point - b.Position))
				continue;
			var extra = DistanceXZ(a.Position, point) + DistanceXZ(point, b.Position) - length;
			if (extra > remaining || probe.GetWallClearance(point, clearance + 1) < clearance + 0.5f ||
				!probe.HasClearGroundLos(a.Position, point, clearance) || !probe.HasClearGroundLos(point, b.Position, clearance))
				continue;

			path.Insert(++i, new Waypoint(point) { IsSoftGuide = true, BypassClearance = clearance });
			remaining -= extra;
		}

		static bool SharpensTurn(Vector3 adjacent, Vector3 original, Vector3 proposed)
		{
			adjacent.Y = original.Y = proposed.Y = 0;
			return Vector3.Dot(adjacent, Vector3.Normalize(proposed)) > Vector3.Dot(adjacent, Vector3.Normalize(original));
		}
	}

	// Evaluate overlapping windows along the whole route, never across a special traversal.
	private static void SmoothCorners(MacroRoute route, LocalNavProbe probe, float amount, float variety, CancellationToken cancel)
	{
		var path = route.Waypoints;
		var remaining = route.BaselineLength * (1 + MathF.Max(variety, amount * 0.2f)) - ComputePathLengthXZ(path);
		var radius = 0.45f + amount;
		for (int i = 0; i + 2 < path.Count; ++i)
		{
			cancel.ThrowIfCancellationRequested();
			if (path[i].Type != Navmesh.AreaId.Default || path[i + 1].Type != Navmesh.AreaId.Default)
				continue;

			var start = path[i].Position;
			var length = DistanceXZ(start, path[i + 1].Position);
			var end = i + 1;
			while (end + 1 < path.Count && end - i < 6 && path[end + 1].Type == Navmesh.AreaId.Default)
			{
				length += DistanceXZ(path[end].Position, path[end + 1].Position);
				++end;
			}

			for (; end >= i + 2; --end)
			{
				var goal = path[end].Position;
				var distance = DistanceXZ(start, goal);
				if (distance > 2 && probe.HasClearGroundLos(start, goal, radius))
				{
					path.RemoveRange(i + 1, end - i - 1);
					remaining += length - distance;
					break;
				}

				if (distance > 8 && TryBypass(start, goal, distance, length, end - i - 1, out var a, out var b, out var extra))
				{
					path.RemoveRange(i + 1, end - i - 1);
					path.InsertRange(i + 1, [new Waypoint(a) { BypassClearance = radius }, new Waypoint(b) { BypassClearance = radius }]);
					remaining -= extra;
					i += 2;
					break;
				}
				length -= DistanceXZ(path[end - 1].Position, goal);
			}
		}

		// Move both turns into open space, leaving a straight section beside the obstacle.
		bool TryBypass(Vector3 start, Vector3 goal, float distance, float length, int turns,
			out Vector3 first, out Vector3 last, out float extra)
		{
			first = last = default;
			extra = 0;
			var side = new Vector3(start.Z - goal.Z, 0, goal.X - start.X) / distance;
			var best = float.PositiveInfinity;
			ReadOnlySpan<float> offsets = [2, -2, 4, -4, 6, -6];
			foreach (var scale in offsets)
			{
				cancel.ThrowIfCancellationRequested();
				var offset = side * (scale * radius);
				var p = Vector3.Lerp(start, goal, 0.25f) + offset;
				var q = Vector3.Lerp(start, goal, 0.75f) + offset;
				var cost = DistanceXZ(start, p) + DistanceXZ(p, q) + DistanceXZ(q, goal) - length;
				if (cost > remaining || cost > length * 0.2f * amount)
					continue;
				if (!probe.TrySnapGround(p, 0.1f, 1, out p) || !probe.TrySnapGround(q, 0.1f, 1, out q))
					continue;
				cost = DistanceXZ(start, p) + DistanceXZ(p, q) + DistanceXZ(q, goal) - length;
				if (cost > remaining || cost > length * 0.2f * amount || !probe.HasClearGroundLos(start, p, radius) ||
					!probe.HasClearGroundLos(p, q, radius) || !probe.HasClearGroundLos(q, goal, radius))
					continue;
				var space = MathF.Min(probe.GetWallClearance(p, 4), probe.GetWallClearance(q, 4));
				var score = cost + (2 - turns) * 0.5f - amount * space;
				if (space < radius + 0.5f || score >= MathF.Min(best, 0))
					continue;
				best = score;
				first = p;
				last = q;
				extra = cost;
			}
			return float.IsFinite(best);
		}
	}
}
