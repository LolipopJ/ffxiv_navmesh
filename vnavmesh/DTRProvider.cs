using Dalamud.Game.Gui.Dtr;
using Navmesh.Localization;
using Navmesh.Movement;
using System;

namespace Navmesh;

public class DTRProvider : IDisposable
{
    private NavmeshManager _manager;
    private AsyncMoveRequest _asyncMove;
    private FollowPath _followPath;
    private IDtrBarEntry _dtrBarEntry;
    private (string Lang, bool Detailed, int ProgressPct, bool Ready, bool PathfindInProgress, int NumQueued, bool AsyncMoveActive, bool IsMoving)? _lastState;

    public DTRProvider(NavmeshManager manager, AsyncMoveRequest asyncMove, FollowPath followPath)
    {
        _manager = manager;
        _asyncMove = asyncMove;
        _followPath = followPath;
        _dtrBarEntry = Service.DtrBar.Get("vnavmesh");
    }

    public void Dispose()
    {
        _dtrBarEntry.Remove();
    }

    public void Update()
    {
        _dtrBarEntry.Shown = Service.Config.EnableDTR;
        if (!_dtrBarEntry.Shown)
            return;

        var loadProgress = _manager.LoadTaskProgress;
        var progressPct = loadProgress >= 0 ? (int)MathF.Round(loadProgress * 100f) : -1;
        var ready = _manager.Navmesh != null;
        var detailed = Service.Config.ShowQueryStatusInDTR;
        var pathfindInProgress = _manager.PathfindInProgress;
        var numQueued = _manager.NumQueuedPathfindRequests;
        var asyncMoveActive = _asyncMove.TaskInProgress;
        var isMoving = _followPath.Waypoints.Count > 0;

        var state = (Loc.ActiveLanguage, detailed, progressPct, ready, pathfindInProgress, numQueued, asyncMoveActive, isMoving);
        if (_lastState == state)
            return;
        _lastState = state;

        var meshStatus = progressPct >= 0 ? $"{progressPct}%" : ready ? Loc.T("dtr.ready") : Loc.T("dtr.not_ready");
        var statusText = Loc.T("dtr.prefix") + meshStatus;

        if (detailed)
        {
            if (pathfindInProgress || numQueued > 0)
            {
                var activeCount = pathfindInProgress ? 1 : 0;
                statusText += Loc.Format("dtr.queries", activeCount);
                if (numQueued > 0)
                    statusText += Loc.Format("dtr.queued", numQueued);
            }

            if (asyncMoveActive)
                statusText += Loc.T("dtr.pathfinding");
            if (isMoving)
                statusText += Loc.T("dtr.moving");
        }
        else if (asyncMoveActive || isMoving)
        {
            statusText = Loc.T("dtr.simple_pathfinding");
        }

        _dtrBarEntry.Text = statusText;
    }
}
