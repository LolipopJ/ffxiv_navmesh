using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Navmesh.Movement;

public readonly record struct Waypoint(Vector3 Position, Navmesh.AreaId Type)
{
	public Waypoint(Vector3 Position) : this(Position, Navmesh.AreaId.Default) { }
}

public class FollowPath : IDisposable
{
	public bool MovementAllowed = true;
	public bool IgnoreDeltaY = false;
	public float Tolerance = 0.25f;
	public float DestinationTolerance = 0;
	public Vector3? OriginalDestination { get; private set; }
	public List<Waypoint> Waypoints = [];
	public int PathGeneration { get; private set; }
	public bool ReplanEligible { get; private set; }
	public bool IsInSpecialPath =>
		(Waypoints.Count > 0 && Waypoints[0].Type is Navmesh.AreaId.ClientPath or Navmesh.AreaId.ClientPathEnd or Navmesh.AreaId.Warp)
		|| Service.Condition.Any(ConditionFlag.Jumping61, ConditionFlag.Unknown101);

	private IDalamudPluginInterface _dalamud;
	private NavmeshManager _manager;
	private OverrideCamera _camera = new();
	private OverrideMovement _movement = new();
	private DateTime _nextJump;

	private Vector3? posPreviousFrame;
	private Vector3? _cornerCutWaypointPos;
	private float _cornerCutRadius;
	private Vector3? _cornerCutLastLosCheckPos;
	private Vector3? _lookaheadWaypointPos;
	private Vector3? _lookaheadLastPos;
	private Vector3? _lookaheadCachedTarget;
	private Vector3? _lookaheadPopLastLosPos;

	private double _millisecondsWithNoSignificantMovement = 0;

	public event Action<Vector3, bool, float>? OnStuck;

	// entries in dalamud shared data cache must be reference types, so we use an array
	private readonly bool[] _sharedPathIsRunning;

	private const string _sharedPathTag = "vnav.PathIsRunning";

	public FollowPath(IDalamudPluginInterface dalamud, NavmeshManager manager)
	{
		_dalamud = dalamud;
		_sharedPathIsRunning = _dalamud.GetOrCreateData<bool[]>(_sharedPathTag, () => [false]);
		_manager = manager;
		_manager.OnNavmeshChanged += OnNavmeshChanged;
		OnNavmeshChanged(_manager.Navmesh, _manager.Query);
	}

	public void Dispose()
	{
		UpdateSharedState(false);
		_dalamud.RelinquishData(_sharedPathTag);
		_manager.OnNavmeshChanged -= OnNavmeshChanged;
		_camera.Dispose();
		_movement.Dispose();
	}

	private void UpdateSharedState(bool isRunning) => _sharedPathIsRunning[0] = isRunning;

	public void Update(IFramework fwk)
	{
		var player = Service.ObjectTable.LocalPlayer;
		if (player == null)
			return;

		bool hadWaypoints = Waypoints.Count > 0;
		while (Waypoints.Count > 0)
		{
			var (a, iid) = Waypoints[0];
			var b = player.Position;
			var c = posPreviousFrame ?? b;

			if (DestinationTolerance > 0)
			{
				var origDest = OriginalDestination;
				var goalWasJittered = origDest.HasValue && (Waypoints[^1].Position - origDest.Value).LengthSquared() > 0.01f;
				if (!goalWasJittered && (b - (origDest ?? Waypoints[^1].Position)).Length() <= DestinationTolerance)
				{
					Waypoints.Clear();
					break;
				}
			}

			if (CheckCondition(iid, out var proceed))
			{
				if (proceed)
					Waypoints.RemoveAt(0);

				break;
			}

			if (IgnoreDeltaY)
			{
				a.Y = 0;
				b.Y = 0;
				c.Y = 0;
			}

			var distToSeg = DistanceToLineSegment(a, b, c);
			if (distToSeg > Tolerance)
			{
				if (!ShouldEarlyPopIntermediateWaypoint(player.Position, distToSeg) && !ShouldPopForLookahead(player.Position, distToSeg))
					break;
			}

			Waypoints.RemoveAt(0);
		}


		if (Waypoints.Count == 0)
		{
			if (hadWaypoints)
			{
				++PathGeneration;
				ReplanEligible = false;
				OriginalDestination = null;
				ResetCornerCutCache();
			}
			posPreviousFrame = player.Position;
			_movement.Enabled = _camera.Enabled = false;
			_camera.SpeedH = _camera.SpeedV = default;
			_movement.DesiredPosition = player.Position;
			UpdateSharedState(false);
		}
		else
		{
			if (Service.Config.StopOnStuck && posPreviousFrame.HasValue)
			{
				var delta = (float)fwk.UpdateDelta.TotalSeconds;
				if (delta > 0f)
				{
					float speed = Vector3.Distance(player.Position, posPreviousFrame.Value) / delta;
					if (speed <= Service.Config.StuckTolerance)
						_millisecondsWithNoSignificantMovement += fwk.UpdateDelta.TotalMilliseconds;
					else
						_millisecondsWithNoSignificantMovement = 0;

					if (_millisecondsWithNoSignificantMovement >= Service.Config.StuckTimeoutMs)
					{
						var destinationPos = OriginalDestination ?? Waypoints[^1].Position;
						Stop();
						OnStuck?.Invoke(destinationPos, !IgnoreDeltaY, DestinationTolerance);
						return;
					}
				}
			}

			posPreviousFrame = player.Position;

			if (Service.Config.CancelMoveOnUserInput && _movement.UserInput)
			{
				Stop();
				return;
			}

			OverrideAFK.ResetTimers();
			_movement.Enabled = MovementAllowed;
			var nextWaypointPos = Waypoints[0].Position;
			var steerTarget = ComputeLookaheadTarget(player.Position);
			_movement.DesiredPosition = steerTarget;
			_movement.IsFinalWaypoint = Waypoints.Count == 1;
			if (nextWaypointPos.Y > player.Position.Y && !Service.Condition[ConditionFlag.InFlight] && !Service.Condition[ConditionFlag.Diving] && !IgnoreDeltaY) //Only do this bit if on a flying path
			{
				// walk->fly transition (TODO: reconsider?)
				if (Service.Condition[ConditionFlag.Mounted])
					ExecuteJump(); // Spam jump to take off
				else
				{
					_movement.Enabled = false; // Don't move, since it'll just run on the spot
					return;
				}
			}

			_camera.Enabled = Service.Config.AlignCameraToMovement;
			_camera.SpeedH = _camera.SpeedV = 360.Degrees();
			var cameraDir = _movement.SmoothedDirectionH ?? Angle.FromDirectionXZ(steerTarget - player.Position);
			_camera.DesiredAzimuth = cameraDir + 180.Degrees();
			_camera.DesiredAltitude = Service.Config.AlignCameraHeight.Degrees();
		}
	}

	private static float DistanceToLineSegment(Vector3 v, Vector3 a, Vector3 b)
	{
		var ab = b - a;
		var av = v - a;

		if (ab.Length() == 0 || Vector3.Dot(av, ab) <= 0)
			return av.Length();

		var bv = v - b;
		if (Vector3.Dot(bv, ab) >= 0)
			return bv.Length();

		return Vector3.Cross(ab, av).Length() / ab.Length();
	}

	private static bool CheckCondition(Navmesh.AreaId areaId, out bool proceed)
	{
		proceed = false;

		switch (areaId)
		{
			case Navmesh.AreaId.Warp:
				// TODO: teleport via aetheryte
				return false;
			case Navmesh.AreaId.ClientPath:
				// 61 is most dungeon clientpaths, 101 is cosmoliners
				proceed = Service.Condition.Any(ConditionFlag.Jumping61, ConditionFlag.Unknown101);
				return true;
			case Navmesh.AreaId.ClientPathEnd:
				// if we don't check the condition here, a path of two consecutive clientpaths will be terminated early (common in cosmic exploration)
				proceed = !Service.Condition.Any(ConditionFlag.Jumping61, ConditionFlag.Unknown101);
				return true;
			default:
				return false;
		}
	}

	public void Stop()
	{
		++PathGeneration;
		ReplanEligible = false;
		OriginalDestination = null;
		ResetCornerCutCache();
		UpdateSharedState(false);
		_millisecondsWithNoSignificantMovement = 0;
		Waypoints.Clear();
	}

	private unsafe void ExecuteJump()
	{
		// Unable to jump while diving, prevents spamming error messages.
		if (Service.Condition[ConditionFlag.Diving])
			return;

		if (DateTime.Now >= _nextJump)
		{
			ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
			_nextJump = DateTime.Now.AddMilliseconds(100);
		}
	}

	public void Move(List<Waypoint> waypoints, bool ignoreDeltaY, float destTolerance = 0, bool replanEligible = false, Vector3? originalDestination = null)
	{
		++PathGeneration;
		ReplanEligible = replanEligible;
		OriginalDestination = originalDestination;
		ResetCornerCutCache();
		UpdateSharedState(true);
		Waypoints = waypoints;
		IgnoreDeltaY = ignoreDeltaY;
		DestinationTolerance = destTolerance;
	}

	private void ResetCornerCutCache()
	{
		_cornerCutWaypointPos = null;
		_cornerCutLastLosCheckPos = null;
		_lookaheadWaypointPos = null;
		_lookaheadLastPos = null;
		_lookaheadCachedTarget = null;
		_lookaheadPopLastLosPos = null;
	}

	private bool HasSteeringLineOfSight(Vector3 from, Vector3 to)
	{
		var query = _manager.Query;
		if (query == null)
			return false;
		return IgnoreDeltaY ? query.HasMeshLineOfSight(from, to) : query.HasVolumeLineOfSight(from, to);
	}

	private float SteeringDistance(Vector3 a, Vector3 b)
	{
		if (!IgnoreDeltaY)
			return Vector3.Distance(a, b);
		var dx = a.X - b.X;
		var dz = a.Z - b.Z;
		return MathF.Sqrt(dx * dx + dz * dz);
	}

	private bool CanUseLookahead()
	{
		if (!Service.Config.EnableLookaheadSteering || Waypoints.Count < 2)
			return false;
		if (Waypoints[0].Type != Navmesh.AreaId.Default || Waypoints[1].Type != Navmesh.AreaId.Default)
			return false;
		if (!IgnoreDeltaY && !Service.Condition[ConditionFlag.InFlight] && !Service.Condition[ConditionFlag.Diving])
			return false;
		return true;
	}

	private bool ShouldPopForLookahead(Vector3 playerPos, float distToSeg)
	{
		if (!CanUseLookahead())
			return false;

		var lookahead = Service.Config.LookaheadDistance;
		var wp0 = Waypoints[0].Position;
		var wp1 = Waypoints[1].Position;
		var popRadius = MathF.Max(Tolerance, lookahead * 0.5f);

		var nearCorner = distToSeg <= popRadius;
		var mergedOntoNext = false;
		if (!nearCorner && distToSeg <= lookahead)
		{
			var p = playerPos;
			var a = wp0;
			var b = wp1;
			if (IgnoreDeltaY)
			{
				p.Y = 0;
				a.Y = 0;
				b.Y = 0;
			}
			mergedOntoNext = DistanceToLineSegment(p, a, b) <= MathF.Max(Tolerance, 0.5f) && Vector3.Dot(p - a, b - a) > 0f;
		}

		if (!nearCorner && !mergedOntoNext)
			return false;

		if (_lookaheadPopLastLosPos is { } lastPop && (playerPos - lastPop).LengthSquared() < 0.04f)
			return false;

		_lookaheadPopLastLosPos = playerPos;
		return HasSteeringLineOfSight(playerPos, wp1);
	}

	private Vector3 ComputeLookaheadTarget(Vector3 playerPos)
	{
		var wp0 = Waypoints[0].Position;
		if (!CanUseLookahead())
			return wp0;

		var lookahead = Service.Config.LookaheadDistance;
		var d0 = SteeringDistance(playerPos, wp0);
		if (d0 >= lookahead)
		{
			_lookaheadWaypointPos = wp0;
			_lookaheadLastPos = playerPos;
			_lookaheadCachedTarget = wp0;
			return wp0;
		}

		if (_lookaheadWaypointPos == wp0 && _lookaheadCachedTarget is { } cached && _lookaheadLastPos is { } lastPos && (playerPos - lastPos).LengthSquared() < 0.04f)
			return cached;

		var remaining = lookahead - d0;
		var candidate = wp0;
		var maxSegs = Math.Min(Waypoints.Count - 1, 4);
		for (int i = 0; i < maxSegs; ++i)
		{
			if (Waypoints[i + 1].Type != Navmesh.AreaId.Default)
				break;
			var a = Waypoints[i].Position;
			var b = Waypoints[i + 1].Position;
			var segLen = SteeringDistance(a, b);
			if (segLen >= remaining && segLen > 1e-4f)
			{
				candidate = Vector3.Lerp(a, b, remaining / segLen);
				break;
			}
			remaining -= segLen;
			candidate = b;
		}

		var chosen = wp0;
		if (HasSteeringLineOfSight(playerPos, candidate))
		{
			chosen = candidate;
		}
		else
		{
			var half = Vector3.Lerp(wp0, candidate, 0.5f);
			if (HasSteeringLineOfSight(playerPos, half))
				chosen = half;
		}

		_lookaheadWaypointPos = wp0;
		_lookaheadLastPos = playerPos;
		_lookaheadCachedTarget = chosen;
		return chosen;
	}

	private bool ShouldEarlyPopIntermediateWaypoint(Vector3 playerPos, float distToSeg)
	{
		if (!Service.Config.EnableIntermediateCornerCut || !IgnoreDeltaY || Waypoints.Count <= 1)
			return false;
		if (Waypoints[0].Type != Navmesh.AreaId.Default || Waypoints[1].Type != Navmesh.AreaId.Default)
			return false;

		var maxCut = MathF.Max(Tolerance, Service.Config.IntermediateCornerCutRadius);
		if (maxCut <= Tolerance || distToSeg > maxCut)
			return false;

		var wpPos = Waypoints[0].Position;
		if (_cornerCutWaypointPos != wpPos)
		{
			_cornerCutWaypointPos = wpPos;
			_cornerCutRadius = Tolerance + Random.Shared.NextSingle() * (maxCut - Tolerance);
			_cornerCutLastLosCheckPos = null;
		}
		if (distToSeg > _cornerCutRadius)
			return false;
		if (_cornerCutLastLosCheckPos is { } lastCheck && (playerPos - lastCheck).LengthSquared() < 0.04f)
			return false;

		_cornerCutLastLosCheckPos = playerPos;
		return _manager.Query?.HasMeshLineOfSight(playerPos, Waypoints[1].Position) == true;
	}

	// Seamlessly swaps waypoints without clearing Path.IsRunning or bumping PathGeneration
	public bool ReplaceWaypoints(List<Waypoint> waypoints, int expectedGeneration)
	{
		if (expectedGeneration != PathGeneration || Waypoints.Count == 0 || waypoints.Count == 0 || IsInSpecialPath)
			return false;

		var player = Service.ObjectTable.LocalPlayer;
		if (player != null)
		{
			var query = _manager.Query;
			// Drop leading waypoint(s) already behind the player from async query latency only when corridor & LOS are safe
			while (waypoints.Count > 1 && waypoints[0].Type == Navmesh.AreaId.Default)
			{
				var a = waypoints[0].Position;
				var b = waypoints[1].Position;
				var p = player.Position;
				if (IgnoreDeltaY)
				{
					a.Y = 0;
					b.Y = 0;
					p.Y = 0;
				}
				var ab = b - a;
				var ap = p - a;
				if (ap.LengthSquared() > 25f || Vector3.Dot(ap, ab) < 0f || DistanceToLineSegment(p, a, b) > 2.0f)
					break;
				if (query == null)
					break;
				var hasLos = IgnoreDeltaY
					? query.HasMeshLineOfSight(player.Position, waypoints[1].Position)
					: query.HasVolumeLineOfSight(player.Position, waypoints[1].Position);
				if (!hasLos)
					break;
				waypoints.RemoveAt(0);
			}
		}

		Waypoints = waypoints;
		ResetCornerCutCache();
		UpdateSharedState(true);
		return true;
	}

	private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
	{
		++PathGeneration;
		ReplanEligible = false;
		OriginalDestination = null;
		ResetCornerCutCache();
		UpdateSharedState(false);
		Waypoints.Clear();
	}
}
