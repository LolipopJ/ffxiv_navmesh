using Dalamud.Game.ClientState.Conditions;
using System;
using System.Numerics;

namespace Navmesh.Movement;

internal sealed class GroundActions
{
	private readonly MountedTakeoff _takeoff = new();
	private readonly LocalNavProbe _probe = new(ordinaryOnly: true);
	private float _activity = 0.5f;
	private float _targetActivity = 0.5f;
	private float _phaseTime;
	private float _untilAction = 2;
	private float _pause;
	private bool _longPause;
	private float _duration;
	private float _elapsed;
	private bool _sway;
	private float _side;
	private int _jumps;
	private bool _chain;
	private bool _awaitingJump;
	private bool _airborne;
	private float _groundTime;
	private float _nextCheck;
	private bool _clear;

	internal bool Paused => _pause > 0;

	internal void End()
	{
		_takeoff.End();
		_probe.Bind(null);
		CancelActions();
		_airborne = _awaitingJump = false;
		_groundTime = 0;
	}

	private void CancelActions()
	{
		_pause = _duration = _nextCheck = 0;
		_jumps = 0;
		_clear = false;
	}

	internal void UpdateSetting(bool active)
	{
		var settings = Service.Config.Humanization;
		_takeoff.Update(active && settings.ManualTakeoff && settings.Activity > 0 &&
			(settings.Jump > 0 || settings.Chain > 0) && Service.Condition[ConditionFlag.Mounted]);
	}

	internal bool Update(Navmesh? mesh, Vector3 pos, ref Vector3 target, float speed, float dt, bool allowed, bool fieldOperation)
	{
		var c = Service.Config.Humanization;
		var mounted = Service.Condition[ConditionFlag.Mounted];
		var jumping = Service.Condition.Any(ConditionFlag.Jumping, ConditionFlag.Jumping61);
		if (jumping)
		{
			_airborne = true;
			_awaitingJump = false;
			_groundTime = 0;
		}
		else if (_airborne)
		{
			_airborne = false;
			_groundTime = 0;
		}
		else
			_groundTime += dt;

		var delta = target - pos;
		delta.Y = 0;
		var look = Math.Max(mounted ? 10f : 6f, speed * 1.1f);
		if (!allowed || mesh == null || c.Activity <= 0 || delta.Length() < look ||
			Service.Condition.Any(ConditionFlag.InFlight, ConditionFlag.Diving, ConditionFlag.Unknown101))
		{
			CancelActions();
			return false;
		}

		if (Paused)
		{
			_pause = (_longPause ? c.LongPause : c.Pause) > 0 ? _pause - dt : 0;
			return false;
		}
		if (speed < 0.5f && !jumping)
		{
			CancelActions();
			return false;
		}

		// Activity survives short requests, but scheduled actions never cross tasks.
		_phaseTime -= dt;
		if (_phaseTime <= 0)
		{
			_targetActivity = Random.Shared.NextSingle();
			_phaseTime = 8 + Random.Shared.NextSingle() * 20;
		}
		_activity += (_targetActivity - _activity) * Math.Min(dt * 0.4f, 1);
		var pace = 1 + (_activity - 0.5f) * (1.8f - 0.014f * Math.Max(0, c.Stability));
		_untilAction -= dt * pace * c.Activity / 100;
		// Airborne positions cannot be used to verify landing space for the next jump.
		if (jumping && _duration <= 0)
			return false;
		if (_untilAction > 0 && _duration <= 0 && _jumps == 0)
			return false;

		if (!_probe.HasMesh)
			_probe.Bind(mesh);
		var forward = Vector3.Normalize(delta);
		_nextCheck -= dt;
		if (!jumping && (_nextCheck <= 0 || _untilAction <= 0))
		{
			_nextCheck = 0.12f;
			_clear = ClearRun(pos, forward, look, mounted);
		}
		if (!_clear)
		{
			_untilAction = 1;
			CancelActions();
			return false;
		}

		if (_untilAction <= 0 && _duration <= 0 && _jumps == 0 && !jumping && _groundTime > 0.4f)
		{
			_untilAction = 2 + Random.Shared.NextSingle() * 5;
			_chain = false;
			var total = Math.Max(0, c.LongPause) * (mounted ? 0.25f : 0.5f) + Math.Max(0, c.Pause) * (mounted ? 0.5f : 1)
				+ Math.Max(0, c.Jump) + Math.Max(0, c.Chain) + Math.Max(0, c.Sway) + Math.Max(0, c.Drift);
			var roll = Random.Shared.NextSingle() * Math.Max(320, total);
			bool Pick(int weight, float scale = 1) => (roll -= Math.Max(0, weight) * scale) < 0;
			if (Pick(c.LongPause, mounted ? 0.25f : 0.5f))
			{
				_longPause = true;
				_pause = 3 + Random.Shared.NextSingle() * 3;
			}
			else if (Pick(c.Pause, mounted ? 0.5f : 1))
			{
				_longPause = false;
				_pause = 0.2f + Random.Shared.NextSingle() * 1.6f;
			}
			else if (Pick(c.Chain))
			{
				_chain = true;
				_jumps = Random.Shared.Next(2, 5);
			}
			else if (Pick(c.Jump))
				_jumps = 1;
			else if ((_sway = Pick(c.Sway)) || Pick(c.Drift))
			{
				_elapsed = 0;
				_duration = (mounted ? 2.2f : 1.5f) * (0.8f + Random.Shared.NextSingle() * 0.5f);
				_side = Random.Shared.Next(100) < 35 + c.Seed % 31 ? 1 : -1;
				if (Random.Shared.Next(200) < c.Jump)
					_jumps = 1;
			}
		}

		if (_duration > 0)
		{
			_elapsed += dt;
			var strength = _sway ? c.Sway : c.Drift;
			if (_elapsed >= _duration || strength <= 0)
				_duration = 0;
			else
			{
				var wave = MathF.Sin(MathF.PI * (_sway ? 4 : 1) * _elapsed / _duration);
				var amount = _side * wave * (_sway ? 1.4f : 0.5f) * (0.5f + strength / 200f);
				var adjusted = pos + forward * look + new Vector3(-forward.Z, 0, forward.X) * amount;
				if (_probe.HasClearGroundLos(pos, adjusted))
					target = adjusted;
				else
					_duration = 0;
			}
		}

		if (_jumps == 0 || jumping || _groundTime < 0.45f)
			return false;
		if (_awaitingJump || (_chain ? c.Chain : c.Jump) <= 0 ||
			!ClearRun(pos, Vector3.Normalize(target - pos), look, mounted) || (mounted && !_takeoff.AllowJump(c.ManualTakeoff, fieldOperation)))
		{
			_jumps = 0;
			return false;
		}
		--_jumps;
		_awaitingJump = true;
		_groundTime = 0;
		return true;
	}

	private bool ClearRun(Vector3 pos, Vector3 forward, float look, bool mounted)
	{
		var end = pos + forward * look;
		if (!_probe.HasClearGroundLos(pos, end, mounted ? 2.3f : 2f) || _probe.GetWallClearance(pos, 2.5f) < 2)
			return false;
		for (int i = 1; i <= 3; ++i)
		{
			var point = pos + forward * (look * i / 3);
			if (!_probe.TrySnapGround(point, 0.1f, 0.65f, out var floor) ||
				_probe.GetWallClearance(floor, 2.5f) < 2)
				return false;
		}
		return true;
	}
}
