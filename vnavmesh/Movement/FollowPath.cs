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

	private int _millisecondsWithNoSignificantMovement = 0;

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

			if (DestinationTolerance > 0 && (b - Waypoints[^1].Position).Length() <= DestinationTolerance)
			{
				Waypoints.Clear();
				break;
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

			if (DistanceToLineSegment(a, b, c) > Tolerance)
				break;

			Waypoints.RemoveAt(0);
		}


		if (Waypoints.Count == 0)
		{
			if (hadWaypoints)
			{
				++PathGeneration;
				ReplanEligible = false;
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
						_millisecondsWithNoSignificantMovement += (int)fwk.UpdateDelta.TotalMilliseconds;
					else
						_millisecondsWithNoSignificantMovement = 0;

					if (_millisecondsWithNoSignificantMovement >= Service.Config.StuckTimeoutMs)
					{
						var destination = Waypoints[^1];
						Stop();
						OnStuck?.Invoke(destination.Position, !IgnoreDeltaY, DestinationTolerance);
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
			_movement.DesiredPosition = Waypoints[0].Position;
			if (_movement.DesiredPosition.Y > player.Position.Y && !Service.Condition[ConditionFlag.InFlight] && !Service.Condition[ConditionFlag.Diving] && !IgnoreDeltaY) //Only do this bit if on a flying path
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
			_camera.DesiredAzimuth = Angle.FromDirectionXZ(_movement.DesiredPosition - player.Position) + 180.Degrees();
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

	public void Move(List<Waypoint> waypoints, bool ignoreDeltaY, float destTolerance = 0, bool replanEligible = false)
	{
		++PathGeneration;
		ReplanEligible = replanEligible;
		UpdateSharedState(true);
		Waypoints = waypoints;
		IgnoreDeltaY = ignoreDeltaY;
		DestinationTolerance = destTolerance;
	}

	// Seamlessly swaps waypoints without clearing Path.IsRunning or bumping PathGeneration
	public bool ReplaceWaypoints(List<Waypoint> waypoints, int expectedGeneration)
	{
		if (expectedGeneration != PathGeneration || Waypoints.Count == 0 || waypoints.Count == 0 || IsInSpecialPath)
			return false;

		var player = Service.ObjectTable.LocalPlayer;
		if (player != null)
		{
			// Drop leading waypoint(s) already behind the player from async query latency to avoid brief snap-back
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
				if (ap.LengthSquared() <= 25f && Vector3.Dot(ap, ab) >= 0f)
					waypoints.RemoveAt(0);
				else
					break;
			}
		}

		Waypoints = waypoints;
		UpdateSharedState(true);
		return true;
	}

	private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
	{
		++PathGeneration;
		ReplanEligible = false;
		UpdateSharedState(false);
		Waypoints.Clear();
	}
}
