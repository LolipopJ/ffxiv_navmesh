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
	internal float BypassClearance { get; init; }
	internal bool IsSoftGuide { get; init; }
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
	internal int RequestGeneration { get; private set; }
	internal GroundPolicy Policy { get; private set; }
	public int PathGeneration { get; private set; }
	public Vector3? CurrentLocalGoal => _navigator.CurrentLocalGoal;
	public bool IsInSpecialPath =>
		(Waypoints.Count > 0 && Waypoints[0].Type is Navmesh.AreaId.ClientPath or Navmesh.AreaId.ClientPathEnd or Navmesh.AreaId.Warp)
		|| Service.Condition.Any(ConditionFlag.Jumping61, ConditionFlag.Unknown101);

	private IDalamudPluginInterface _dalamud;
	private NavmeshManager _manager;
	private OverrideCamera _camera = new();
	private OverrideMovement _movement = new();
	private readonly GroundActions _actions = new();
	private LocalNavProbe _probe = new();
	private RollingHeuristicNavigator _navigator = new();
	private NavProfile _sessionProfile = NavProfile.CreateRandom();
	private DateTime _nextJump;

	private Vector3? posPreviousFrame;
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
		_actions.End();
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
		var actions = Policy.Actions && Policy.Enabled && MovementAllowed && player != null && Waypoints.Count > 0
			&& !Service.Condition.Any(ConditionFlag.InFlight, ConditionFlag.Diving);
		_actions.UpdateSetting(actions && !Policy.FieldOperation);
		if (player == null)
			return;

		var dt = (float)fwk.UpdateDelta.TotalSeconds;
		var currentSpeed = posPreviousFrame.HasValue && dt > 0f
			? Vector3.Distance(player.Position, posPreviousFrame.Value) / dt
			: 0f;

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
			var effectiveTol = Waypoints.Count == 1 && IgnoreDeltaY ? MathF.Max(Tolerance, 0.45f) : Tolerance;
			if (distToSeg > effectiveTol)
				break;

			Waypoints.RemoveAt(0);
		}

		if (Waypoints.Count == 0)
		{
			if (hadWaypoints)
			{
				_actions.End();
				++PathGeneration;
				OriginalDestination = null;
				_navigator.Reset();
			}
			posPreviousFrame = player.Position;
			_movement.Enabled = _camera.Enabled = false;
			_movement.TurnSmoothSpeedDeg = float.PositiveInfinity;
			_camera.SpeedH = _camera.SpeedV = default;
			_movement.DesiredPosition = player.Position;
			UpdateSharedState(false);
			return;
		}

		if (!MovementAllowed || _actions.Paused)
			_millisecondsWithNoSignificantMovement = 0;
		else if (Service.Config.StopOnStuck && posPreviousFrame.HasValue && dt > 0f)
		{
			if (currentSpeed <= Service.Config.StuckTolerance)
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

		posPreviousFrame = player.Position;

		if (Service.Config.CancelMoveOnUserInput && _movement.UserInput)
		{
			Stop();
			return;
		}

		var steerTarget = Waypoints[0].Position;
		var turnSpeedDeg = float.PositiveInfinity;

		if (Service.Config.NavMode == NavigationMode.Heuristic)
		{
			var canUseHeuristic = IgnoreDeltaY || Service.Condition[ConditionFlag.InFlight] || Service.Condition[ConditionFlag.Diving];
			if (canUseHeuristic)
			{
				if (_navigator.ActiveRoute == null)
				{
					_navigator.AttachRoute(new MacroRoute
					{
						Waypoints = Waypoints,
						IsFlying = !IgnoreDeltaY,
						OriginalDestination = OriginalDestination ?? Waypoints[^1].Position,
						DestinationTolerance = DestinationTolerance,
					}, _sessionProfile);
				}
				var fwd = new Vector3(MathF.Sin(player.Rotation), 0f, MathF.Cos(player.Rotation));
				var decision = _navigator.Update(player.Position, fwd, currentSpeed, dt, Tolerance, _probe);
				if (decision.ReachedDestination)
				{
					_actions.End();
					Waypoints.Clear();
					++PathGeneration;
					OriginalDestination = null;
					_navigator.Reset();
					_movement.Enabled = _camera.Enabled = false;
					_movement.TurnSmoothSpeedDeg = float.PositiveInfinity;
					_camera.SpeedH = _camera.SpeedV = default;
					_movement.DesiredPosition = player.Position;
					UpdateSharedState(false);
					return;
				}
				if (decision.RequestGlobalReplan)
				{
					var destinationPos = OriginalDestination ?? Waypoints[^1].Position;
					Stop();
					OnStuck?.Invoke(destinationPos, !IgnoreDeltaY, DestinationTolerance);
					return;
				}
				steerTarget = decision.SteerTarget;
				turnSpeedDeg = decision.AdaptiveTurnSpeedDeg;
			}
		}
		else
		{
			_navigator.Reset();
		}

		if (Policy.Actions)
		{
			var ordinary = Waypoints[0].Type is Navmesh.AreaId.Default or Navmesh.AreaId.None;
			var closeToGoal = NavmeshQuery.DistanceXZ(player.Position, Waypoints[^1].Position) < DestinationTolerance + MathF.Max(6f, currentSpeed);
			if (_actions.Update(_manager.Navmesh, player.Position, ref steerTarget, currentSpeed, dt,
				actions && ordinary && !closeToGoal && !_movement.UserInput, Policy.FieldOperation))
				ExecuteJump();
		}
		OverrideAFK.ResetTimers();
		_movement.Enabled = MovementAllowed;
		var nextWaypointPos = Waypoints[0].Position;
		_movement.Paused = _actions.Paused;
		_movement.DesiredPosition = steerTarget;
		_movement.TurnSmoothSpeedDeg = turnSpeedDeg;
		_movement.IsFinalWaypoint = Waypoints.Count == 1;
		if (MovementAllowed && nextWaypointPos.Y > player.Position.Y && !Service.Condition[ConditionFlag.InFlight] && !Service.Condition[ConditionFlag.Diving] && !IgnoreDeltaY) //Only do this bit if on a flying path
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

		_camera.Enabled = !_actions.Paused && Service.Config.AlignCameraToMovement;
		_camera.SpeedH = _camera.SpeedV = 360.Degrees();
		var cameraDir = _movement.SmoothedDirectionH ?? Angle.FromDirectionXZ(steerTarget - player.Position);
		_camera.DesiredAzimuth = cameraDir + 180.Degrees();
		_camera.DesiredAltitude = Service.Config.AlignCameraHeight.Degrees();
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
		_actions.End();
		++RequestGeneration;
		_movement.Enabled = _camera.Enabled = false;
		++PathGeneration;
		OriginalDestination = null;
		_navigator.Reset();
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

	public void Move(List<Waypoint> waypoints, bool ignoreDeltaY, float destTolerance = 0, Vector3? originalDestination = null, bool ipc = false)
	{
		MoveRoute(new MacroRoute
		{
			Waypoints = waypoints,
			IsFlying = !ignoreDeltaY,
			OriginalDestination = originalDestination ?? (waypoints.Count > 0 ? waypoints[^1].Position : default),
			DestinationTolerance = destTolerance,
		}, GroundPolicy.Start(!ignoreDeltaY, ipc, suppliedPath: true));
	}

	internal void MoveRoute(MacroRoute route, GroundPolicy policy)
	{
		_actions.End();
		++RequestGeneration;
		Policy = policy;
		_millisecondsWithNoSignificantMovement = 0;
		++PathGeneration;
		OriginalDestination = route.OriginalDestination;
		UpdateSharedState(route.Waypoints.Count > 0);
		Waypoints = route.Waypoints;
		IgnoreDeltaY = !route.IsFlying;
		DestinationTolerance = route.DestinationTolerance;
		if (Service.Config.NavMode == NavigationMode.Heuristic && route.Waypoints.Count > 0)
			_navigator.AttachRoute(route, policy.Optimize && policy.Enabled
				? NavProfile.CreateRandom(Service.Config.Humanization.Seed)
				: _sessionProfile);
		else
			_navigator.Reset();
	}

	private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
	{
		_actions.End();
		++RequestGeneration;
		++PathGeneration;
		OriginalDestination = null;
		_probe.Bind(navmesh);
		_navigator.Reset();
		_sessionProfile = NavProfile.CreateRandom();
		UpdateSharedState(false);
		Waypoints.Clear();
	}
}
