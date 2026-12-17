using Dalamud.Bindings.ImGui;
using Navmesh.Localization;
using Navmesh.Movement;
using Navmesh.NavVolume;
using System;
using System.IO;
using System.Numerics;

namespace Navmesh.Debug;

class DebugNavmeshManager : IDisposable
{
	private NavmeshManager _manager;
	private FollowPath _path;
	private AsyncMoveRequest _asyncMove;
	private DTRProvider _dtr;
	private UITree _tree = new();
	private DebugDrawer _dd;
	private DebugGameCollision _coll;
	private Vector3 _target;

	private DebugDetourNavmesh? _drawNavmesh;
	private DebugVoxelMap? _debugVoxelMap;
	private DebugLinks? _debugLinks;
	private string _configDirectory;
	private string _bitmapExportPath;

	public DebugNavmeshManager(DebugDrawer dd, DebugGameCollision coll, NavmeshManager manager, FollowPath path, AsyncMoveRequest move, DTRProvider dtr, string configDir)
	{
		_manager = manager;
		_path = path;
		_asyncMove = move;
		_dtr = dtr;
		_dd = dd;
		_coll = coll;
		_configDirectory = configDir;
		_bitmapExportPath = Path.Combine(configDir, "navmesh.bmp");
		_manager.OnNavmeshChanged += OnNavmeshChanged;
	}

	public void Dispose()
	{
		_manager.OnNavmeshChanged -= OnNavmeshChanged;
		_drawNavmesh?.Dispose();
		_debugVoxelMap?.Dispose();
	}

	public void Draw()
	{
		var progress = _manager.LoadTaskProgress;
		if (progress >= 0)
		{
			ImGui.ProgressBar(progress, new Vector2(200, 0));
		}
		else
		{
			ImGui.SetNextItemWidth(100);
			if (ImGui.Button($"{Loc.T("debug.manager.reload")}###mgr_reload"))
				_manager.Reload(true);
			ImGui.SameLine();
			if (ImGui.Button($"{Loc.T("debug.manager.rebuild")}###mgr_rebuild"))
				_manager.Reload(false);
		}
		ImGui.SameLine();
		ImGui.TextUnformatted(_manager.CurrentKey);
		ImGui.TextUnformatted(Loc.Format("debug.manager.tasks", _manager.PathfindInProgress ? 1 : 0, _manager.NumQueuedPathfindRequests));

		if (_manager.Navmesh == null || _manager.Query == null)
			return;

		var player = Service.ObjectTable.LocalPlayer;
		var playerPos = player?.Position ?? default;
		ImGui.TextUnformatted(Loc.Format("debug.manager.player_pos", playerPos));
		if (ImGui.Button($"{Loc.T("debug.manager.set_target_current")}###mgr_target_cur"))
			_target = player?.Position ?? default;
		ImGui.SameLine();
		if (ImGui.Button($"{Loc.T("debug.manager.set_target_target")}###mgr_target_tgt"))
			_target = player?.TargetObject?.Position ?? default;
		ImGui.SameLine();
		if (ImGui.Button($"{Loc.T("debug.manager.set_target_flag")}###mgr_target_flag"))
			_target = MapUtils.FlagToPoint(_manager.Query) ?? default;
		ImGui.SameLine();
		ImGui.TextUnformatted(Loc.Format("debug.manager.current_target", _target));

		ImGui.SetNextItemWidth(260);
		ImGui.InputText($"{Loc.T("debug.manager.export_bitmap_path")}###mgr_export_bmp_path", ref _bitmapExportPath, 512);
		ImGui.SameLine();
		if (ImGui.Button($"{Loc.T("debug.manager.export_bitmap")}###mgr_export_bmp"))
			ExportBitmap(_manager.Navmesh, _manager.Query, playerPos);

		if (player != null)
		{
			ImGui.SameLine();
			if (ImGui.Button($"{Loc.T("debug.manager.record_seed")}###mgr_record_seed"))
				FloodFill.Get()?.AddPoint(Service.ClientState.TerritoryType, playerPos);

			ImGui.SameLine();
			if (ImGui.Button($"{Loc.T("debug.manager.dump_polygons")}###mgr_dump_polys"))
				_manager.Envelope(playerPos);
		}

		ImGui.Checkbox($"{Loc.T("debug.manager.allow_movement")}###mgr_allow_move", ref _path.MovementAllowed);
		ImGui.Checkbox($"{Loc.T("debug.manager.use_raycasts")}###mgr_use_raycasts", ref _manager.UseRaycasts);
		ImGui.Checkbox($"{Loc.T("debug.manager.use_string_pulling")}###mgr_string_pull", ref _manager.UseStringPulling);
		if (ImGui.Button($"{Loc.T("debug.manager.pathfind_navmesh")}###mgr_pf_mesh"))
			_asyncMove.MoveTo(_target, false);
		ImGui.SameLine();
		if (ImGui.Button($"{Loc.T("debug.manager.pathfind_volume")}###mgr_pf_vol"))
			_asyncMove.MoveTo(_target, true);

		DrawPosition("Player", playerPos);
		DrawPosition("Target", _target);
		DrawPosition("Flag", MapUtils.FlagToPoint(_manager.Query) ?? default);
		DrawPosition("Floor", _manager.Query.FindPointOnFloor(playerPos) ?? default);

		_drawNavmesh ??= new(_manager.Navmesh.Mesh, _manager.Query.MeshQuery, _manager.Query.LastPath, _tree, _dd);
		_drawNavmesh.Draw();
		if (_manager.Navmesh.Volume != null)
		{
			_debugVoxelMap ??= new(_manager.Navmesh.Volume, _manager.Query.VolumeQuery, _tree, _dd);
			_debugVoxelMap.Draw();
		}

		_debugLinks ??= new(_manager.Navmesh, _dd);
		_debugLinks.Draw();
	}

	private void DrawPosition(string tag, Vector3 position)
	{
		_manager.Navmesh!.Mesh.CalcTileLoc(position.SystemToRecast(), out var tileX, out var tileZ);
		_tree.LeafNode($"{tag} position: {position:f3}, tile: {tileX}x{tileZ}, poly: {_manager.Query!.FindNearestMeshPoly(position):X}");
		var voxel = _manager.Query.FindNearestVolumeVoxel(position);
		if (_tree.LeafNode($"{tag} voxel: {voxel:X}###{tag}voxel").SelectedOrHovered && voxel != VoxelMap.InvalidVoxel)
			_debugVoxelMap?.VisualizeVoxel(voxel);
	}

	private void ExportBitmap(Navmesh navmesh, NavmeshQuery query, Vector3 startingPos)
	{
		var rawPath = _bitmapExportPath.Trim();
		var path = string.IsNullOrEmpty(rawPath)
			? Path.Combine(_configDirectory, "navmesh.bmp")
			: Path.IsPathRooted(rawPath)
				? rawPath
				: Path.Combine(_configDirectory, rawPath);
		try
		{
			var dir = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(dir))
				Directory.CreateDirectory(dir);
			_manager.BuildBitmap([startingPos], path, 0.5f);
			Service.Log.Information($"Bitmap exported: {path}");
			Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {Loc.Format("chat.bitmap_exported", path)}");
		}
		catch (Exception ex)
		{
			Service.Log.Error($"Failed to export bitmap to {path}: {ex}");
			Service.ChatGui.PrintError($"[{Service.PluginInterface.Manifest.Name}] {Loc.Format("chat.bitmap_export_failed", path, ex.Message)}");
		}
	}

	private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
	{
		_drawNavmesh?.Dispose();
		_drawNavmesh = null;
		_debugVoxelMap?.Dispose();
		_debugVoxelMap = null;
	}
}
