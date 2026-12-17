using Dalamud.Game.ClientState.Conditions;
using Navmesh.Movement;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Navmesh;

public class AsyncMoveRequest : IDisposable
{
	private NavmeshManager _manager;
	private FollowPath _follow;
	private Task<List<Waypoint>>? _pendingTask;
	private bool _pendingFly;
	private Vector3 _pendingDest;
	private float _pendingDestRange;

	private const float ReplanMinRemainingDistance = 5f;

	private Task<List<Waypoint>>? _replanTask;
	private CancellationTokenSource? _replanCts;
	private int _replanGeneration;
	private int _lastObservedGeneration = -1;
	private int _tripArcSide;
	private DateTime? _nextReplanAt;

	public bool TaskInProgress => _pendingTask != null;

	public AsyncMoveRequest(NavmeshManager manager, FollowPath follow)
	{
		_manager = manager;
		_follow = follow;

		_follow.OnStuck += (dest, fly, range) =>
		{
			if (!Service.Config.RetryOnStuck)
				return;

			MoveTo(dest, fly, range);
		};
	}

	public void Dispose()
	{
		if (_replanCts != null)
		{
			try { _replanCts.Cancel(); } catch { }
		}
		if (_replanTask != null)
		{
			try { _replanTask.Wait(); } catch { }
			_replanTask.Dispose();
			_replanTask = null;
		}
		_replanCts?.Dispose();
		_replanCts = null;

		if (_pendingTask != null)
		{
			if (!_pendingTask.IsCompleted)
				_pendingTask.Wait();
			_pendingTask.Dispose();
			_pendingTask = null;
		}
	}

	public void Update()
	{
		if (_pendingTask != null && _pendingTask.IsCompleted)
		{
			Service.Log.Information($"Pathfinding complete");
			try
			{
				_follow.Move(_pendingTask.Result, !_pendingFly, _pendingDestRange, replanEligible: true, originalDestination: _pendingDest);
				_lastObservedGeneration = _follow.PathGeneration;
				_nextReplanAt = null;
			}
			catch (Exception ex)
			{
				Plugin.DuoLog(ex, "Failed to find path");
			}
			_pendingTask.Dispose();
			_pendingTask = null;
		}

		UpdateRandomReplan();
	}

	public bool MoveTo(Vector3 dest, bool fly, float range = 0)
	{
		if (_pendingTask != null)
		{
			Service.Log.Error($"Pathfinding task is in progress...");
			return false;
		}

		CancelReplan();
		_nextReplanAt = null;
		_tripArcSide = PickRandomArcSide();

		var toleranceStr = range > 0 ? $" within {range}y" : "";

		Service.Log.Info($"Queueing {(fly ? "fly" : "move")}-to {dest:f3}{toleranceStr}");
		_pendingTask = _manager.QueryPath(Service.ObjectTable.LocalPlayer?.Position ?? default, dest, fly, range: range, allowPerturbation: true, preferredSide: _tripArcSide);
		_pendingFly = fly;
		_pendingDest = dest;
		_pendingDestRange = range;
		return true;
	}

	private void UpdateRandomReplan()
	{
		if (_follow.PathGeneration != _lastObservedGeneration)
		{
			_lastObservedGeneration = _follow.PathGeneration;
			_tripArcSide = PickRandomArcSide();
			CancelReplan();
			_nextReplanAt = null;
		}

		if (_replanTask != null && _replanTask.IsCompleted)
		{
			try
			{
				if (_replanTask.IsCompletedSuccessfully && _replanTask.Result.Count > 0)
				{
					if (_follow.ReplaceWaypoints(_replanTask.Result, _replanGeneration))
						Service.Log.Debug($"[RandomReplan] Seamlessly swapped {_replanTask.Result.Count} waypoints");
				}
				else if (_replanTask.IsFaulted && _replanTask.Exception != null)
				{
					Service.Log.Debug($"[RandomReplan] Background replan failed: {_replanTask.Exception.GetBaseException().Message}");
				}
			}
			catch (Exception ex)
			{
				Service.Log.Debug($"[RandomReplan] Failed to apply replan result: {ex.Message}");
			}
			_replanTask.Dispose();
			_replanTask = null;
			_replanCts?.Dispose();
			_replanCts = null;
			ScheduleNextReplan();
		}

		var cfg = Service.Config;
		if (!cfg.EnableRandomReplan || _follow.Waypoints.Count == 0 || !(_follow.ReplanEligible || cfg.ReplanTakeOverManualPath))
		{
			_nextReplanAt = null;
			if (_replanTask != null)
				CancelReplan();
			return;
		}

		if (_nextReplanAt == null)
			ScheduleNextReplan();

		if (_replanTask != null || _pendingTask != null || DateTime.UtcNow < _nextReplanAt!.Value)
			return;

		var player = Service.ObjectTable.LocalPlayer;
		if (player == null || !_follow.MovementAllowed || _manager.Navmesh == null || _manager.Query == null || _manager.HasAnyActivePathfinds || _follow.IsInSpecialPath)
		{
			ScheduleNextReplan();
			return;
		}

		var fly = !_follow.IgnoreDeltaY;
		if (fly && !Service.Condition[ConditionFlag.InFlight] && !Service.Condition[ConditionFlag.Diving])
		{
			ScheduleNextReplan();
			return;
		}

		var dest = _follow.OriginalDestination ?? _follow.Waypoints[^1].Position;
		var remainingDist = fly
			? Vector3.Distance(player.Position, dest)
			: MathF.Sqrt(MathF.Pow(player.Position.X - dest.X, 2) + MathF.Pow(player.Position.Z - dest.Z, 2));
		var minDist = MathF.Max(ReplanMinRemainingDistance, _follow.DestinationTolerance + 1f);
		if (remainingDist < minDist)
		{
			ScheduleNextReplan();
			return;
		}

		try
		{
			if (_tripArcSide == 0)
				_tripArcSide = PickRandomArcSide();
			_replanCts = new CancellationTokenSource();
			_replanGeneration = _follow.PathGeneration;
			_replanTask = _manager.QueryPath(player.Position, dest, fly, range: _follow.DestinationTolerance, externalCancel: _replanCts.Token, allowPerturbation: true, isBackground: true, preferredSide: _tripArcSide);
			_nextReplanAt = null;
			Service.Log.Debug($"[RandomReplan] Queued background {(fly ? "fly" : "move")} replan to {dest:f3} (remaining={remainingDist:f1}y)");
		}
		catch (Exception ex)
		{
			Service.Log.Debug($"[RandomReplan] Could not queue background replan: {ex.Message}");
			CancelReplan();
			ScheduleNextReplan();
		}
	}

	private static int PickRandomArcSide() => Random.Shared.Next(2) == 0 ? -1 : 1;

	private void ScheduleNextReplan()
	{
		var minMs = Service.Config.ReplanMinMs;
		var maxMs = Math.Max(minMs, Service.Config.ReplanMaxMs);
		var delayMs = maxMs > minMs ? Random.Shared.Next(minMs, maxMs + 1) : minMs;
		_nextReplanAt = DateTime.UtcNow.AddMilliseconds(delayMs);
	}

	private void CancelReplan()
	{
		if (_replanCts != null)
		{
			try { _replanCts.Cancel(); } catch { }
			var cts = _replanCts;
			var task = _replanTask;
			_replanCts = null;
			_replanTask = null;
			if (task != null)
			{
				_ = task.ContinueWith(t =>
				{
					_ = t.Exception;
					cts.Dispose();
				}, TaskScheduler.Default);
			}
			else
			{
				cts.Dispose();
			}
		}
		else
		{
			_replanTask = null;
		}
	}
}
