using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Navmesh.Localization;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Numerics;

namespace Navmesh;

public enum NavigationMode
{
    Classic,
    Heuristic,
}

public class Config
{
    private const int _version = 1;

    public string Language = Loc.Auto;
    public bool AutoLoadNavmesh = true;
    public bool EnableDTR = true;
    public bool ShowQueryStatusInDTR = true;
    public bool AlignCameraToMovement;
    public float AlignCameraHeight = -15;
    public bool ShowWaypoints;
    public bool ForceShowGameCollision;
    public bool CancelMoveOnUserInput;
    public bool StopOnStuck = false;
    public float StuckTolerance = 0.5f;
    public int StuckTimeoutMs = 500;
    public bool RetryOnStuck = true;
    public NavigationMode NavMode = NavigationMode.Heuristic;
    public float RouteVarietyPercent = 10f;
    public bool ApplyVarietyToIpcPathfind = true;
    public HumanizationSettings Humanization = HumanizationSettings.Create();

    internal float VarietyFactor => NavMode == NavigationMode.Heuristic ? Math.Clamp(RouteVarietyPercent / 20f, 0f, 1f) : 0f;
    internal float RouteToleranceRatio => NavMode == NavigationMode.Heuristic ? Math.Clamp(RouteVarietyPercent / 100f, 0f, 0.20f) : 0f;
    public int BuildMaxCores = 1;
    public bool UseCustomNavmeshSettings = false;
    public bool PreserveTerritoryCustomizations = true;
    public NavmeshSettings CustomNavmeshSettings = new();

    private static readonly int realMaxCores = Environment.ProcessorCount;

    internal int Revision { get; private set; }
    private int _activeNavmeshPresetRev = -1;
    private NavmeshSettingsPreset? _activeNavmeshPreset;

    public event Action? Modified;

    public void NotifyModified()
    {
        Revision++;
        Modified?.Invoke();
    }

    public NavmeshSettings GetEffectiveNavmeshSettings(NavmeshCustomization customization)
    {
        if (!UseCustomNavmeshSettings)
            return customization.Settings;
        var custom = CustomNavmeshSettings ?? new NavmeshSettings();
        return PreserveTerritoryCustomizations
            ? custom.WithTerritoryOverrides(customization.Settings)
            : custom.Clone();
    }

    public void ResetCustomNavmeshSettings()
    {
        CustomNavmeshSettings = new NavmeshSettings();
        NotifyModified();
    }

    public void ApplyCustomNavmeshPreset(NavmeshSettingsPreset preset)
    {
        CustomNavmeshSettings ??= new NavmeshSettings();
        CustomNavmeshSettings.ApplyPreset(preset);
        if (preset != NavmeshSettingsPreset.Default)
            UseCustomNavmeshSettings = true;
        NotifyModified();
    }

    public void Draw(NavmeshManager? navmeshManager = null)
    {
        DrawLanguageSelector();
        ImGui.Separator();

        if (ImGui.Checkbox($"{Loc.T("config.auto_load")}###auto_load", ref AutoLoadNavmesh))
            NotifyModified();
        if (ImGui.Checkbox($"{Loc.T("config.enable_dtr")}###enable_dtr", ref EnableDTR))
            NotifyModified();
        if (ImGui.Checkbox($"{Loc.T("config.show_query_status_dtr")}###show_query_status_dtr", ref ShowQueryStatusInDTR))
            NotifyModified();
        if (ImGui.Checkbox($"{Loc.T("config.align_camera")}###align_camera", ref AlignCameraToMovement))
            NotifyModified();
        using (ImRaii.Disabled(!AlignCameraToMovement))
        {
            ImGui.SetNextItemWidth(200);
            if (ImGui.SliderFloat($"{Loc.T("config.align_camera_height")}###align_camera_height", ref AlignCameraHeight, -75, 75))
                NotifyModified();
            ImGuiComponents.HelpMarker(Loc.T("config.align_camera_height.help"));
        }
        if (ImGui.Checkbox($"{Loc.T("config.show_waypoints")}###show_waypoints", ref ShowWaypoints))
            NotifyModified();
        if (ImGui.Checkbox($"{Loc.T("config.cancel_move_on_input")}###cancel_move_on_input", ref CancelMoveOnUserInput))
            NotifyModified();
        if (ImGui.Checkbox($"{Loc.T("config.stop_on_stuck")}###stop_on_stuck", ref StopOnStuck))
            NotifyModified();

        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt($"{Loc.T("config.build_max_cores")}###build_max_cores", ref BuildMaxCores, -8, realMaxCores))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.build_max_cores.help"));

        if (StopOnStuck)
        {
            if (ImGui.SliderFloat($"{Loc.T("config.stuck_tolerance")}###stuck_tolerance", ref StuckTolerance, 0.5f, 3f))
                NotifyModified();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Loc.T("config.stuck_tolerance.tooltip"));

            if (ImGui.SliderInt($"{Loc.T("config.stuck_timeout")}###stuck_timeout", ref StuckTimeoutMs, 100, 10_000))
                NotifyModified();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Loc.T("config.stuck_timeout.tooltip"));

            if (ImGui.Checkbox($"{Loc.T("config.retry_on_stuck")}###retry_on_stuck", ref RetryOnStuck))
                NotifyModified();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(Loc.T("config.retry_on_stuck.tooltip"));
        }

        ImGui.Separator();
        if (ImGui.CollapsingHeader($"{Loc.T("config.randomization_header")}###nav_randomization"))
        {
            using (ImRaii.PushIndent())
            {
                DrawNavigationSettings();
            }
        }
        ImGui.Separator();        if (ImGui.Checkbox($"{Loc.T("config.use_custom_navmesh")}###use_custom_navmesh", ref UseCustomNavmeshSettings))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.use_custom_navmesh.help"));

        using (ImRaii.Disabled(!UseCustomNavmeshSettings))
        {
            if (ImGui.Checkbox($"{Loc.T("config.preserve_territory_customizations")}###preserve_territory_customizations", ref PreserveTerritoryCustomizations))
                NotifyModified();
            ImGuiComponents.HelpMarker(Loc.T("config.preserve_territory_customizations.help"));
        }

        DrawCustomNavmeshPresets(navmeshManager);

        if (ImGui.CollapsingHeader($"{Loc.T("config.custom_props_header")}###custom_navmesh_props"))
        {
            CustomNavmeshSettings ??= new NavmeshSettings();
            if (CustomNavmeshSettings.NumTiles is not { Length: 3 })
                CustomNavmeshSettings.Sanitize();
            using (ImRaii.Disabled(!UseCustomNavmeshSettings))
            using (ImRaii.PushIndent())
            {
                var before = CustomNavmeshSettings.ComputeHash();
                CustomNavmeshSettings.Draw();
                if (CustomNavmeshSettings.ComputeHash() != before)
                    NotifyModified();
            }
            DrawCustomNavmeshRebuildPrompt(navmeshManager, "props");
        }
    }

    private void DrawLanguageSelector()
    {
        Language = Loc.NormalizeConfigLanguage(Language);
        ImGui.SetNextItemWidth(220);
        using (var combo = ImRaii.Combo($"{Loc.T("config.language")}###language", GetLanguageLabel(Language)))
        {
            if (combo)
            {
                foreach (var value in Loc.SupportedConfigValues)
                {
                    var selected = value == Language;
                    if (ImGui.Selectable($"{GetLanguageLabel(value)}###lang_{value}", selected))
                    {
                        Language = value;
                        Loc.Apply(Language, Service.PluginInterface.UiLanguage);
                        NotifyModified();
                    }
                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }
            }
        }
        ImGuiComponents.HelpMarker(Loc.T("config.language.help"));
    }

    private static string GetLanguageLabel(string value) => value switch
    {
        Loc.En => Loc.T("config.language.en"),
        Loc.ZhHans => Loc.T("config.language.zh_hans"),
        Loc.ZhHant => Loc.T("config.language.zh_hant"),
        _ => Loc.T("config.language.auto"),
    };

    public void Save(FileInfo file)
    {
        try
        {
            JObject jContents = new()
            {
                { "Version", _version },
                { "Payload", JObject.FromObject(this) }
            };
            File.WriteAllText(file.FullName, jContents.ToString());
        }
        catch (Exception e)
        {
            Service.Log.Error($"Failed to save config to {file.FullName}: {e}");
        }
    }

    public void Load(FileInfo file)
    {
        try
        {
            var contents = File.ReadAllText(file.FullName);
            var json = JObject.Parse(contents);
            var version = (int?)json["Version"] ?? 0;
            if (json["Payload"] is JObject payload)
            {
                payload = ConvertConfig(payload, version);
                var thisType = GetType();
                foreach (var (f, data) in payload)
                {
                    var thisField = thisType.GetField(f);
                    if (thisField != null)
                    {
                        var value = data?.ToObject(thisField.FieldType);
                        if (value != null)
                        {
                            thisField.SetValue(this, value);
                        }
                    }
                }
            }
            CustomNavmeshSettings ??= new NavmeshSettings();
            CustomNavmeshSettings.Sanitize();
            Language = Loc.NormalizeConfigLanguage(Language);
            StuckTolerance = float.IsFinite(StuckTolerance) ? Math.Clamp(StuckTolerance, 0.5f, 3f) : 0.5f;
            SanitizeNavigationSettings();
            Revision++;
        }
        catch (Exception e)
        {
            Service.Log.Error($"Failed to load config from {file.FullName}: {e}");
        }
    }

    private void DrawNavigationSettings()
    {
        ImGui.SetNextItemWidth(220);
        var modeLabel = GetNavModeLabel(NavMode);
        using (var combo = ImRaii.Combo($"{Loc.T("config.nav_mode")}###nav_mode", modeLabel))
        {
            if (combo)
            {
                foreach (var mode in Enum.GetValues<NavigationMode>())
                {
                    var selected = mode == NavMode;
                    if (ImGui.Selectable($"{GetNavModeLabel(mode)}###nav_mode_{mode}", selected))
                    {
                        NavMode = mode;
                        NotifyModified();
                    }
                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }
            }
        }
        ImGuiComponents.HelpMarker(Loc.T("config.nav_mode.help"));

        using (ImRaii.Disabled(NavMode != NavigationMode.Heuristic))
        {
            ImGui.SetNextItemWidth(200);
            if (ImGui.SliderFloat($"{Loc.T("config.route_variety_pct")}###route_variety_pct", ref RouteVarietyPercent, 0f, 20f, "%.0f%%"))
                NotifyModified();
            ImGuiComponents.HelpMarker(Loc.T("config.route_variety_pct.help"));
        }

        if (ImGui.Checkbox($"{Loc.T("config.apply_perturbation_to_ipc")}###apply_variety_to_ipc", ref ApplyVarietyToIpcPathfind))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.apply_perturbation_to_ipc.help"));

        using (ImRaii.Disabled(NavMode != NavigationMode.Heuristic))
        {
            if (Humanization.Draw())
                NotifyModified();
        }
    }

    private static string GetNavModeLabel(NavigationMode mode) => mode switch
    {
        NavigationMode.Classic => Loc.T("config.nav_mode.classic"),
        _ => Loc.T("config.nav_mode.heuristic"),
    };

    public NavmeshSettingsPreset? GetActiveCustomNavmeshPreset()
    {
        if (_activeNavmeshPresetRev == Revision)
            return _activeNavmeshPreset;
        _activeNavmeshPresetRev = Revision;
        if (!UseCustomNavmeshSettings)
            _activeNavmeshPreset = NavmeshSettingsPreset.Default;
        else
        {
            CustomNavmeshSettings ??= new NavmeshSettings();
            _activeNavmeshPreset = CustomNavmeshSettings.MatchPreset();
        }
        return _activeNavmeshPreset;
    }
    private void DrawCustomNavmeshPresets(NavmeshManager? navmeshManager)
    {
        ImGui.TextUnformatted(Loc.T("config.navmesh_presets"));
        ImGuiComponents.HelpMarker(Loc.T("config.navmesh_presets.help"));

        var active = GetActiveCustomNavmeshPreset();
        DrawCustomNavmeshPresetButton(NavmeshSettingsPreset.Default, "config.navmesh_preset.default", "config.navmesh_preset.default.tooltip", "navmesh_preset_default", active == NavmeshSettingsPreset.Default);
        ImGui.SameLine();
        DrawCustomNavmeshPresetButton(NavmeshSettingsPreset.StableDirect, "config.navmesh_preset.stable_direct", "config.navmesh_preset.stable_direct.tooltip", "navmesh_preset_stable_direct", active == NavmeshSettingsPreset.StableDirect);
        ImGui.SameLine();
        DrawCustomNavmeshPresetButton(NavmeshSettingsPreset.NaturalVariety, "config.navmesh_preset.natural_variety", "config.navmesh_preset.natural_variety.tooltip", "navmesh_preset_natural_variety", active == NavmeshSettingsPreset.NaturalVariety);
        ImGui.SameLine();
        DrawCustomNavmeshPresetButton(NavmeshSettingsPreset.HighVariety, "config.navmesh_preset.high_variety", "config.navmesh_preset.high_variety.tooltip", "navmesh_preset_high_variety", active == NavmeshSettingsPreset.HighVariety);

        DrawCustomNavmeshRebuildPrompt(navmeshManager, "presets");
    }

    private static void DrawCustomNavmeshRebuildPrompt(NavmeshManager? navmeshManager, string idSuffix)
    {
        if (navmeshManager is not { IsCurrentNavmeshOutdated: true })
            return;

        ImGui.Spacing();
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(1.0f, 0.85f, 0.35f, 1.0f)))
            ImGui.TextWrapped(Loc.T("config.navmesh_rebuild_needed"));
        using (ImRaii.Disabled(navmeshManager.LoadTaskProgress >= 0))
        {
            if (ImGui.Button($"{Loc.T("window.bar.rebuild")}###config_navmesh_rebuild_{idSuffix}"))
                navmeshManager.Reload(false);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(Loc.T("window.bar.rebuild.tooltip"));
            ImGui.SameLine();
            if (ImGui.Button($"{Loc.T("window.bar.clear_cache_rebuild")}###config_navmesh_clear_rebuild_{idSuffix}"))
                navmeshManager.ClearAllCacheAndRebuild();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(Loc.T("window.bar.clear_cache_rebuild.tooltip"));
        }
    }

    private void DrawCustomNavmeshPresetButton(NavmeshSettingsPreset preset, string labelKey, string tooltipKey, string id, bool isActive)
    {
        if (DrawSelectablePresetButton(labelKey, tooltipKey, id, isActive))
            ApplyCustomNavmeshPreset(preset);
    }

    private static bool DrawSelectablePresetButton(string labelKey, string tooltipKey, string id, bool isActive)
    {
        var style = ImGui.GetStyle();
        using var btnColor = ImRaii.PushColor(ImGuiCol.Button, style.Colors[(int)ImGuiCol.ButtonActive], isActive);
        using var hoverColor = ImRaii.PushColor(ImGuiCol.ButtonHovered, style.Colors[(int)ImGuiCol.ButtonActive], isActive);
        using var borderColor = ImRaii.PushColor(ImGuiCol.Border, style.Colors[(int)ImGuiCol.CheckMark], isActive);
        using var borderSize = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1.5f, isActive);
        var clicked = ImGui.Button($"{Loc.T(labelKey)}###{id}");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(Loc.T(tooltipKey));
        return clicked;
    }

    public void SanitizeNavigationSettings()
    {
        if (!Enum.IsDefined(NavMode))
            NavMode = NavigationMode.Heuristic;
        RouteVarietyPercent = float.IsFinite(RouteVarietyPercent) ? Math.Clamp(RouteVarietyPercent, 0f, 20f) : 10f;
    }
    private static JObject ConvertConfig(JObject payload, int version)
    {
        return payload;
    }
}
