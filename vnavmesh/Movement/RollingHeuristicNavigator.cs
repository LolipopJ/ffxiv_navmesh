using System;
using System.Collections.Generic;
using System.Numerics;

namespace Navmesh.Movement;

public readonly record struct NavProfile(
	int PreferredSide,
	float LaneBias,
	float ComfortWallClearance,
	float HorizonScale,
	int NoiseSeed
)
{
	public static NavProfile CreateRandom(int? seed = null)
	{
		var random = seed.HasValue ? new Random(seed.Value) : Random.Shared;
		var side = random.Next(2) == 0 ? -1 : 1;
		var laneBias = side * (0.15f + random.NextSingle() * 0.45f);
		var comfortWall = 0.9f + random.NextSingle() * 0.9f;
		var horizonScale = 0.85f + random.NextSingle() * 0.40f;
		return new NavProfile(side, laneBias, comfortWall, horizonScale, random.Next());
	}
}

public sealed class MacroRoute
{
	public required List<Waypoint> Waypoints { get; init; }
	public List<long> CorridorPolys { get; init; } = [];
	public bool IsFlying { get; init; }
	public Vector3 OriginalDestination { get; init; }
	public float DestinationTolerance { get; init; }
	public float BaselineLength { get; init; }
}

public readonly record struct SteeringDecision(
	Vector3 SteerTarget,
	float AdaptiveTurnSpeedDeg,
	bool ReachedDestination,
	bool RequestGlobalReplan
);

/// <summary>
/// Rolling-horizon heuristic navigator that smoothly transitions across visible waypoints
/// within a dynamic lookahead window and applies lateral lane preference with clearance checks.
/// </summary>
public sealed class RollingHeuristicNavigator
{
	private const float MinGroundHorizon = 10f;
	private const float MaxGroundHorizon = 22f;
	private const float MinFlyingHorizon = 12f;
	private const float MaxFlyingHorizon = 28f;
	private const float BodyRadius = 0.45f;
	private const float ReevalMoveDistSq = 1.5f * 1.5f;
	private const float RefreshNearGoalDist = 2.5f;
	private const float BaseTurnSpeedDeg = 420f;
	private const float TightTurnSpeedDeg = 900f;

	public MacroRoute? ActiveRoute { get; private set; }
	public Vector3? CurrentLocalGoal { get; private set; }

	private NavProfile _profile = NavProfile.CreateRandom();
	private Vector3? _lastDecisionPos;
	private Vector3? _lastWaypoint0;
	private float _lastAdaptiveTurnSpeedDeg = BaseTurnSpeedDeg;
	private int _committedSide;

	public void AttachRoute(MacroRoute route, NavProfile profile)
	{
		ActiveRoute = route;
		_profile = profile;
		CurrentLocalGoal = null;
		_lastDecisionPos = null;
		_lastWaypoint0 = null;
		_lastAdaptiveTurnSpeedDeg = BaseTurnSpeedDeg;
		_committedSide = 0;
	}

	public void Reset()
	{
		ActiveRoute = null;
		CurrentLocalGoal = null;
		_lastDecisionPos = null;
		_lastWaypoint0 = null;
		_lastAdaptiveTurnSpeedDeg = BaseTurnSpeedDeg;
		_committedSide = 0;
	}

	public SteeringDecision Update(
		Vector3 playerPos,
		Vector3 playerForwardXZ,
		float currentSpeed,
		float dt,
		float waypointTolerance,
		LocalNavProbe probe)
	{
		var route = ActiveRoute;
		if (route == null || route.Waypoints.Count == 0)
			return new SteeringDecision(playerPos, BaseTurnSpeedDeg, true, false);

		var waypoints = route.Waypoints;
		var isGround = !route.IsFlying;
		var barrierIdx = FindBarrierIndex(waypoints, playerPos);

		// First, prune any leading waypoints that are already behind the player along the path
		// (e.g. pathfind start position or already-passed intermediate nodes).
		if (waypoints.Count > 1 && waypoints[0].Type == Navmesh.AreaId.Default)
		{
			PrunePassedLeadingWaypoints(playerPos, waypoints, ref barrierIdx, isGround, probe);
		}

		if (barrierIdx == 0)
		{
			var wp0 = waypoints[0].Position;
			CurrentLocalGoal = wp0;
			var dist0 = DistanceMetric(playerPos, wp0, isGround);
			var reachRadius = waypoints.Count == 1 ? MathF.Max(waypointTolerance, route.DestinationTolerance) : waypointTolerance;
			var arrived = waypoints.Count == 1 && dist0 <= reachRadius;
			var turnSpeed0 = dist0 < 2.5f ? float.PositiveInfinity : TightTurnSpeedDeg;
			return new SteeringDecision(wp0, turnSpeed0, arrived, false);
		}

		var horizon = ComputeHorizon(currentSpeed, isGround);
		var wallClearance = isGround && probe.HasMesh ? probe.GetWallClearance(playerPos, 6f) : 6f;

		// Progressively pop redundant geometric waypoints that are already safely bypassed in view.
		if (waypoints.Count > 1 && waypoints[0].Type == Navmesh.AreaId.Default)
		{
			TryPopVisibleWaypoints(playerPos, waypoints, ref barrierIdx, waypointTolerance, horizon, isGround, probe);
		}

		if (barrierIdx == 0)
		{
			var wp0 = waypoints[0].Position;
			CurrentLocalGoal = wp0;
			var dist0 = DistanceMetric(playerPos, wp0, isGround);
			var reachRadius = waypoints.Count == 1 ? MathF.Max(waypointTolerance, route.DestinationTolerance) : waypointTolerance;
			var arrived = waypoints.Count == 1 && dist0 <= reachRadius;
			var turnSpeed0 = dist0 < 2.5f ? float.PositiveInfinity : TightTurnSpeedDeg;
			return new SteeringDecision(wp0, turnSpeed0, arrived, false);
		}

		var wp0Now = waypoints[0].Position;
		var barrierPos = waypoints[barrierIdx].Position;
		var nearBarrier = DistanceMetric(playerPos, barrierPos, isGround) <= 4.0f;
		var nearLocalGoal = CurrentLocalGoal != null && DistanceMetric(playerPos, CurrentLocalGoal.Value, isGround) <= RefreshNearGoalDist;
		// Use center ray (radius 0) to check if the current target is genuinely blocked, so wall-hugging never causes frame-by-frame thrashing.
		var goalLostCenterLos = CurrentLocalGoal != null && !HasCenterLos(playerPos, CurrentLocalGoal.Value, isGround, probe);
		var needReeval = CurrentLocalGoal == null
			|| _lastDecisionPos == null
			|| _lastWaypoint0 != wp0Now
			|| (playerPos - _lastDecisionPos.Value).LengthSquared() >= ReevalMoveDistSq
			|| (nearLocalGoal && !nearBarrier)
			|| goalLostCenterLos;

		if (needReeval)
		{
			var target = ComputeBestLocalGoal(playerPos, playerForwardXZ, waypoints, barrierIdx, horizon, wallClearance, isGround, probe, out var turnSpeed);
			CurrentLocalGoal = target;
			_lastDecisionPos = playerPos;
			_lastWaypoint0 = wp0Now;
			_lastAdaptiveTurnSpeedDeg = turnSpeed;
		}

		var goal = CurrentLocalGoal ?? wp0Now;
		var finalDist = DistanceMetric(playerPos, waypoints[^1].Position, isGround);
		var reached = waypoints.Count == 1 && finalDist <= MathF.Max(waypointTolerance, route.DestinationTolerance);

		var adaptiveTurn = _lastAdaptiveTurnSpeedDeg;
		if (nearBarrier && finalDist < 2.5f)
			adaptiveTurn = float.PositiveInfinity;
		else if (wallClearance < 1.5f)
			adaptiveTurn = MathF.Max(adaptiveTurn, TightTurnSpeedDeg);

		return new SteeringDecision(goal, adaptiveTurn, reached, false);
	}

	private static int FindBarrierIndex(List<Waypoint> waypoints, Vector3 playerPos)
	{
		for (int i = 0; i < waypoints.Count; ++i)
		{
			// Inside the guide radius normal clearance-checked lookahead can round the bend.
			if (waypoints[i].Type != Navmesh.AreaId.Default ||
				(waypoints[i].IsSoftGuide && NavmeshQuery.DistanceXZ(playerPos, waypoints[i].Position) > 4f))
				return i;
		}
		return waypoints.Count - 1;
	}

	private float ComputeHorizon(float currentSpeed, bool isGround)
	{
		var speed = currentSpeed > 0.5f ? currentSpeed : (isGround ? 6f : 12f);
		var raw = speed * 1.8f * _profile.HorizonScale;
		return isGround
			? Math.Clamp(raw, MinGroundHorizon, MaxGroundHorizon)
			: Math.Clamp(raw, MinFlyingHorizon, MaxFlyingHorizon);
	}

	private static void PrunePassedLeadingWaypoints(
		Vector3 playerPos,
		List<Waypoint> waypoints,
		ref int barrierIdx,
		bool isGround,
		LocalNavProbe probe)
	{
		while (waypoints.Count > 1 && barrierIdx > 0 && waypoints[0].Type == Navmesh.AreaId.Default)
		{
			var a = waypoints[0].Position;
			var b = waypoints[1].Position;
			var d0 = DistanceMetric(playerPos, a, isGround);
			var d1 = DistanceMetric(playerPos, b, isGround);
			var segLen = DistanceMetric(a, b, isGround);

			// Drop degenerate zero-length leading waypoints.
			if (segLen < 0.15f)
			{
				waypoints.RemoveAt(0);
				barrierIdx--;
				continue;
			}

			// Drop leading waypoint when player has already moved past it onto segment a->b.
			var passedStart = IsPassedSegmentStart(playerPos, a, b, isGround);
			if (!passedStart)
				break;

			if (waypoints[0].BypassClearance > 0 && !probe.HasClearGroundLos(playerPos, b, waypoints[0].BypassClearance))
				break;

			var distToSeg = DistanceToSegmentMetric(playerPos, a, b, isGround);
			// Only require center LOS (or very close start overlap) so wall-hugging starts never snap back to a behind-player wp0.
			var safeToDrop = d0 <= 1.25f || (distToSeg <= 3.0f && (d1 <= segLen + 1.0f || HasCenterLos(playerPos, b, isGround, probe)));
			if (!safeToDrop)
				break;

			waypoints.RemoveAt(0);
			barrierIdx--;
		}
	}

	private void TryPopVisibleWaypoints(
		Vector3 playerPos,
		List<Waypoint> waypoints,
		ref int barrierIdx,
		float waypointTolerance,
		float horizon,
		bool isGround,
		LocalNavProbe probe)
	{
		var maxPop = Math.Min(barrierIdx, 5);
		for (int pop = 0; pop < maxPop; ++pop)
		{
			if (waypoints[1].Type != Navmesh.AreaId.Default && !(isGround && waypoints[1].Type == Navmesh.AreaId.None))
				break;

			var wp0 = waypoints[0].Position;
			var wp1 = waypoints[1].Position;
			var d0 = DistanceMetric(playerPos, wp0, isGround);
			if (d0 > horizon)
				break;

			if (!isGround && d0 > MathF.Max(waypointTolerance, 1.5f) &&
				Vector3.Distance(playerPos, wp1) > d0 + Vector3.Distance(wp0, wp1) * 0.92f)
				break;
			if (!HasClearLos(playerPos, wp1, isGround, probe, waypoints[0].BypassClearance))
				break;

			waypoints.RemoveAt(0);
			barrierIdx--;
		}
	}

	private Vector3 ComputeBestLocalGoal(
		Vector3 playerPos,
		Vector3 playerForwardXZ,
		List<Waypoint> waypoints,
		int barrierIdx,
		float horizon,
		float wallClearance,
		bool isGround,
		LocalNavProbe probe,
		out float adaptiveTurnSpeed)
	{
		var wp0 = waypoints[0].Position;
		adaptiveTurnSpeed = BaseTurnSpeedDeg;
		if (barrierIdx <= 0 || waypoints.Count <= 1)
			return wp0;

		var maxSeg = Math.Min(barrierIdx, 5);
		var accum = DistanceMetric(playerPos, wp0, isGround);
		var anchor = wp0;
		var tangent = wp0 - playerPos;

		// Advance smoothly along visible segments up to the horizon window.
		if (accum < horizon)
		{
			var remaining = horizon - accum;
			var clearance = BodyRadius;
			for (int i = 0; i < maxSeg; ++i)
			{
				var a = waypoints[i].Position;
				var b = waypoints[i + 1].Position;
				var segLen = DistanceMetric(a, b, isGround);
				if (segLen < 1e-4f)
					continue;

				var targetOnSeg = segLen >= remaining
					? Vector3.Lerp(a, b, remaining / segLen)
					: b;
				clearance = MathF.Max(clearance, waypoints[i].BypassClearance);
				if (HasClearLos(playerPos, targetOnSeg, isGround, probe, clearance))
				{
					anchor = targetOnSeg;
					tangent = b - a;
					if (segLen >= remaining)
						break;
					remaining -= segLen;
					continue;
				}

				// Binary search the farthest clear point along this visible segment for smooth sliding.
				var maxT = segLen >= remaining ? remaining / segLen : 1f;
				float lo = 0f, hi = maxT;
				for (int iter = 0; iter < 5; ++iter)
				{
					var mid = (lo + hi) * 0.5f;
					var probePt = Vector3.Lerp(a, b, mid);
					if (HasClearLos(playerPos, probePt, isGround, probe, clearance))
						lo = mid;
					else
						hi = mid;
				}
				if (lo > 0.05f)
				{
					anchor = Vector3.Lerp(a, b, lo);
					tangent = b - a;
				}
				break;
			}
		}

		// Compute turn sharpness to adapt steering speed automatically.
		var dirToAnchor = NormalizeXZ(anchor - playerPos);
		var fwd = NormalizeXZ(playerForwardXZ);
		if (dirToAnchor != default && fwd != default)
		{
			var cosAngle = Math.Clamp(Vector2.Dot(fwd, dirToAnchor), -1f, 1f);
			var turnRatio = (1f - cosAngle) * 0.5f;
			adaptiveTurnSpeed = BaseTurnSpeedDeg + turnRatio * (TightTurnSpeedDeg - BaseTurnSpeedDeg);
		}

		// Never offset laterally when close to the final destination or a hard anchor.
		var barrierPos = waypoints[barrierIdx].Position;
		var distAnchorToBarrier = DistanceMetric(anchor, barrierPos, isGround);
		var distPlayerToAnchor = DistanceMetric(playerPos, anchor, isGround);
		if (distAnchorToBarrier < 4.0f || distPlayerToAnchor < 4.0f)
		{
			if (distAnchorToBarrier < 2.5f && distPlayerToAnchor < 2.5f)
				adaptiveTurnSpeed = float.PositiveInfinity;
			return anchor;
		}

		// In tight spaces or when variety is 0%, skip lateral lane offsets and follow the smooth sightline.
		var variety = waypoints[0].BypassClearance > 0 ? 0f : Service.Config.VarietyFactor;
		if (!isGround || variety <= 0.001f || wallClearance < 1.5f || !probe.HasMesh)
		{
			if (wallClearance < 1.5f)
				adaptiveTurnSpeed = MathF.Max(adaptiveTurnSpeed, TightTurnSpeedDeg);
			return anchor;
		}

		// Score lateral candidates around the sightline anchor for natural lane variety.
		var tanXZ = NormalizeXZ(tangent);
		if (tanXZ == default)
			return anchor;
		var rightXZ = new Vector2(-tanXZ.Y, tanXZ.X);
		var maxLateral = MathF.Min(2.2f * variety, MathF.Max(0.4f, wallClearance - 0.5f));
		if (maxLateral < 0.35f)
			return anchor;

		var bestScore = float.NegativeInfinity;
		var bestPt = anchor;
		var bestSide = 0;
		float[] offsets = [-1.0f, -0.5f, 0f, 0.5f, 1.0f];

		foreach (var normOff in offsets)
		{
			var side = normOff < -0.1f ? -1 : normOff > 0.1f ? 1 : 0;
			var probePos = new Vector3(anchor.X + rightXZ.X * normOff * maxLateral, anchor.Y, anchor.Z + rightXZ.Y * normOff * maxLateral);
			if (!probe.TrySnapGround(probePos, 0.75f, 1.5f, out var snapped))
				continue;
			if (MathF.Abs(snapped.Y - anchor.Y) > 1.25f)
				continue;
			if (DistanceMetric(playerPos, snapped, true) < 2.0f)
				continue;

			var toCand = NormalizeXZ(snapped - playerPos);
			// Never pick a lateral candidate that pulls backward or sideways relative to path progression.
			if (toCand == default || Vector2.Dot(toCand, dirToAnchor) < 0.5f)
				continue;
			if (!probe.HasClearGroundLos(playerPos, snapped, BodyRadius))
				continue;

			var candClear = probe.GetWallClearance(snapped, 4f);
			if (candClear < BodyRadius + 0.1f)
				continue;

			var progressScore = Vector2.Dot(toCand, tanXZ);
			var turnCost = fwd != default ? (1f - Math.Clamp(Vector2.Dot(fwd, toCand), -1f, 1f)) * 0.5f : 0f;
			var clearScore = MathF.Min(candClear / _profile.ComfortWallClearance, 1f);
			var laneScore = 1f - MathF.Abs(normOff - _profile.LaneBias);
			var switchPenalty = _committedSide != 0 && side != 0 && side != _committedSide ? 0.35f : 0f;
			var score = progressScore * 1.4f - turnCost * 0.5f + clearScore * 0.6f + laneScore * 0.8f * variety - switchPenalty;
			if (score > bestScore)
			{
				bestScore = score;
				bestPt = snapped;
				bestSide = side;
			}
		}
		if (bestSide != 0)
			_committedSide = bestSide;
		return bestPt;
	}

	private static bool HasClearLos(Vector3 from, Vector3 to, bool isGround, LocalNavProbe probe, float clearance)
		=> isGround ? probe.HasClearGroundLos(from, to, MathF.Max(BodyRadius, clearance)) : probe.HasClearVolumeLos(from, to);

	private static bool HasCenterLos(Vector3 from, Vector3 to, bool isGround, LocalNavProbe probe)
		=> isGround ? probe.HasClearGroundLos(from, to, 0f) : probe.HasClearVolumeLos(from, to);

	private static bool IsPassedSegmentStart(Vector3 playerPos, Vector3 a, Vector3 b, bool isGround)
	{
		if (isGround)
		{
			var abx = b.X - a.X;
			var abz = b.Z - a.Z;
			var apx = playerPos.X - a.X;
			var apz = playerPos.Z - a.Z;
			return abx * apx + abz * apz >= 0f;
		}
		return Vector3.Dot(b - a, playerPos - a) >= 0f;
	}

	private static float DistanceToSegmentMetric(Vector3 p, Vector3 a, Vector3 b, bool isGround)
	{
		if (isGround)
		{
			p.Y = 0f;
			a.Y = 0f;
			b.Y = 0f;
		}
		var ab = b - a;
		var lenSq = ab.LengthSquared();
		if (lenSq < 1e-6f)
			return Vector3.Distance(p, a);
		var t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
		return Vector3.Distance(p, a + ab * t);
	}

	private static float DistanceMetric(Vector3 a, Vector3 b, bool isGround)
		=> isGround ? NavmeshQuery.DistanceXZ(a, b) : Vector3.Distance(a, b);

	private static Vector2 NormalizeXZ(Vector3 v)
	{
		var v2 = new Vector2(v.X, v.Z);
		var len = v2.Length();
		return len > 1e-4f ? v2 / len : default;
	}
}
