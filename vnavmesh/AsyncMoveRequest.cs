using Navmesh.Movement;
using System;
using System.Numerics;
using System.Threading.Tasks;

namespace Navmesh;

public class AsyncMoveRequest : IDisposable
{
	private NavmeshManager _manager;
	private FollowPath _follow;
	private Task<MacroRoute>? _pendingTask;
	private GroundPolicy _policy;
	private int _generation;

	public bool TaskInProgress => _pendingTask != null;

	public AsyncMoveRequest(NavmeshManager manager, FollowPath follow)
	{
		_manager = manager;
		_follow = follow;

		_follow.OnStuck += (dest, fly, range) =>
		{
			if (!Service.Config.RetryOnStuck)
				return;
			Queue(dest, fly, range, _follow.Policy with { Actions = false, Optimize = false });
		};
	}

	public void Dispose()
	{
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
				var route = _pendingTask.Result;
				if (_generation == _follow.RequestGeneration)
					_follow.MoveRoute(route, _policy);
			}
			catch (Exception ex)
			{
				Plugin.DuoLog(ex, "Failed to find path");
			}
			_pendingTask.Dispose();
			_pendingTask = null;
		}
	}

	public bool MoveTo(Vector3 dest, bool fly, float range = 0, bool ipc = false)
		=> Queue(dest, fly, range, GroundPolicy.Start(fly, ipc));

	private bool Queue(Vector3 dest, bool fly, float range, GroundPolicy policy)
	{
		if (_pendingTask != null)
		{
			Service.Log.Error($"Pathfinding task is in progress...");
			return false;
		}

		if (!_manager.IsReady)
			return false;

		var toleranceStr = range > 0 ? $" within {range}y" : "";
		Service.Log.Info($"Queueing {(fly ? "fly" : "move")}-to {dest:f3}{toleranceStr}");
		_policy = policy;
		_generation = _follow.RequestGeneration;
		var naturalness = policy.Optimize ? Math.Clamp(Service.Config.Humanization.Naturalness, 0, 100) / 100f : 0;
		_pendingTask = _manager.QueryRoute(Service.ObjectTable.LocalPlayer?.Position ?? default, dest, fly, range: range, allowVariety: true, naturalness: naturalness);
		return true;
	}
}
