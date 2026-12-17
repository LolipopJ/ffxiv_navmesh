using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Navmesh.Debug;
using Navmesh.Localization;
using Navmesh.Movement;
using System;
using System.Numerics;

namespace Navmesh;

public class MainWindow : Window, IDisposable
{
	private NavmeshManager _manager;
	private FollowPath _path;
	private DebugDrawer _dd = new();
	private DebugGameCollision _debugGameColl;
	private DebugNavmeshManager _debugNavmeshManager;
	private DebugNavmeshCustom _debugNavmeshCustom;
	private DebugLayout _debugLayout;
	private string _configDirectory;

	public MainWindow(NavmeshManager manager, FollowPath path, AsyncMoveRequest move, DTRProvider dtr, string configDir) : base(BuildWindowTitle())
	{
		_manager = manager;
		_path = path;
		_configDirectory = configDir;
		_debugGameColl = new(_dd);
		_debugNavmeshManager = new(_dd, _debugGameColl, manager, path, move, dtr, _configDirectory);
		_debugNavmeshCustom = new(_dd, _debugGameColl, manager, _configDirectory);
		_debugLayout = new(_dd, _debugGameColl);
		Loc.LanguageChanged += UpdateWindowTitle;
	}

	public void Dispose()
	{
		Loc.LanguageChanged -= UpdateWindowTitle;
		_debugLayout.Dispose();
		_debugNavmeshCustom.Dispose();
		_debugNavmeshManager.Dispose();
		_debugGameColl.Dispose();
		_dd.Dispose();
	}

	private static string BuildWindowTitle() => $"{Loc.T("window.title")}###vnavmesh_main";

	private void UpdateWindowTitle() => WindowName = BuildWindowTitle();

	public void StartFrame()
	{
		_dd.StartFrame();
	}

	public void EndFrame()
	{
		_debugGameColl.DrawVisualizers();
		if (Service.Config.ShowWaypoints)
		{
			var player = Service.ObjectTable.LocalPlayer;
			if (player != null)
			{
				var from = player.Position;
				var color = 0xff00ff00;
				foreach (var (to, _) in _path.Waypoints)
				{
					_dd.DrawWorldLine(from, to, color);
					_dd.DrawWorldPointFilled(to, 3, 0xff0000ff);
					from = to;
					color = 0xff00ffff;
				}
			}
		}
		_dd.EndFrame();
	}

	private void DrawZoneActionBar()
	{
		var progress = _manager.LoadTaskProgress;
		if (_manager.IsBuildActive)
		{
			ImGui.ProgressBar(Math.Max(0f, progress), new Vector2(200, 0));
			ImGui.SameLine();
			using (ImRaii.Disabled(_manager.IsBuildCancelled))
			{
				if (ImGui.Button($"{Loc.T("window.bar.cancel_build")}###bar_cancel_build"))
					_manager.CancelBuild();
			}
			if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
				ImGui.SetTooltip(Loc.T("window.bar.cancel_build.tooltip"));
		}
		else
		{
			if (ImGui.Button($"{Loc.T("window.bar.reload")}###bar_reload"))
				_manager.Reload(true);
			if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
				ImGui.SetTooltip(Loc.T("window.bar.reload.tooltip"));
			ImGui.SameLine();
			if (ImGui.Button($"{Loc.T("window.bar.rebuild")}###bar_rebuild"))
				_manager.Reload(false);
			if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
				ImGui.SetTooltip(Loc.T("window.bar.rebuild.tooltip"));
			ImGui.SameLine();
			if (ImGui.Button($"{Loc.T("window.bar.clear_cache_rebuild")}###bar_clear_cache_rebuild"))
				_manager.ClearAllCacheAndRebuild();
			if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
				ImGui.SetTooltip(Loc.T("window.bar.clear_cache_rebuild.tooltip"));
		}

		ImGui.SameLine();
		var zoneStatus = string.IsNullOrEmpty(_manager.CurrentKey) ? Loc.T("dtr.not_ready") : _manager.CurrentKey;
		if (_manager.IsBuildCancelled && !string.IsNullOrEmpty(_manager.CurrentKey))
			zoneStatus = $"{zoneStatus} ({Loc.T("dtr.cancelled")})";
		ImGui.TextUnformatted(zoneStatus);
	}

	public override void Draw()
	{
		DrawZoneActionBar();
		ImGui.Separator();
		using (var tabs = ImRaii.TabBar("Tabs"))
		{
			if (tabs)
			{
				using (var tab = ImRaii.TabItem($"{Loc.T("tab.config")}###tab_config"))
					if (tab)
						Service.Config.Draw(_manager);
				using (var tab = ImRaii.TabItem($"{Loc.T("tab.layout")}###tab_layout"))
					if (tab)
						_debugLayout.Draw();
				using (var tab = ImRaii.TabItem($"{Loc.T("tab.collision")}###tab_collision"))
					if (tab)
						_debugGameColl.Draw();
				using (var tab = ImRaii.TabItem($"{Loc.T("tab.navmesh_manager")}###tab_navmesh_manager"))
					if (tab)
						_debugNavmeshManager.Draw();
				using (var tab = ImRaii.TabItem($"{Loc.T("tab.navmesh_custom")}###tab_navmesh_custom"))
					if (tab)
						_debugNavmeshCustom.Draw();
			}
		}
	}
}
