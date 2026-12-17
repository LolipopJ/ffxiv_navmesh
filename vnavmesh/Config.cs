using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Navmesh.Localization;
using Newtonsoft.Json.Linq;
using System;
using System.IO;

namespace Navmesh;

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
    public float RandomnessMultiplier = 1f;
    public bool EnableRandomReplan = false;
    public int ReplanMinMs = 1500;
    public int ReplanMaxMs = 6000;
    public bool ReplanTakeOverManualPath = false;
    public bool EnableGroundCostNoise = false;
    public float GroundCostNoiseStrength = 0.6f;
    public bool EnableGroundWaypointOffset = false;
    public float GroundWaypointOffsetRadius = 2.5f;
    public int BuildMaxCores = 1;
    public bool UseCustomNavmeshSettings = false;
    public bool PreserveTerritoryCustomizations = true;
    public NavmeshSettings CustomNavmeshSettings = new();

    private static readonly int realMaxCores = Environment.ProcessorCount;

    public event Action? Modified;

    public void NotifyModified() => Modified?.Invoke();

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

    public void Draw(NavmeshManager? manager = null)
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
        }
        if (ImGui.Checkbox($"{Loc.T("config.show_waypoints")}###show_waypoints", ref ShowWaypoints))
            NotifyModified();
        if (ImGui.Checkbox($"{Loc.T("config.force_show_collision")}###force_show_collision", ref ForceShowGameCollision))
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

        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat($"{Loc.T("config.randomness_multiplier")}###randomness_multiplier", ref RandomnessMultiplier, 0f, 1.0f, "%.2f"))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.randomness_multiplier.help"));

        ImGui.Separator();
        if (ImGui.Checkbox($"{Loc.T("config.enable_random_replan")}###enable_random_replan", ref EnableRandomReplan))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.enable_random_replan.help"));

        if (EnableRandomReplan)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderInt($"{Loc.T("config.replan_min_ms")}###replan_min_ms", ref ReplanMinMs, 500, 30_000))
                {
                    if (ReplanMaxMs < ReplanMinMs)
                        ReplanMaxMs = ReplanMinMs;
                    NotifyModified();
                }
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderInt($"{Loc.T("config.replan_max_ms")}###replan_max_ms", ref ReplanMaxMs, 500, 30_000))
                {
                    if (ReplanMinMs > ReplanMaxMs)
                        ReplanMinMs = ReplanMaxMs;
                    NotifyModified();
                }
                if (ImGui.Checkbox($"{Loc.T("config.replan_take_over_manual")}###replan_take_over_manual", ref ReplanTakeOverManualPath))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.replan_take_over_manual.help"));
            }
        }

        if (ImGui.Checkbox($"{Loc.T("config.enable_ground_cost_noise")}###enable_ground_cost_noise", ref EnableGroundCostNoise))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.enable_ground_cost_noise.help"));

        if (EnableGroundCostNoise)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderFloat($"{Loc.T("config.ground_cost_noise_strength")}###ground_cost_noise_strength", ref GroundCostNoiseStrength, 0.05f, 3.0f, "%.2f"))
                    NotifyModified();
            }
        }

        if (ImGui.Checkbox($"{Loc.T("config.enable_ground_waypoint_offset")}###enable_ground_waypoint_offset", ref EnableGroundWaypointOffset))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.enable_ground_waypoint_offset.help"));

        if (EnableGroundWaypointOffset)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderFloat($"{Loc.T("config.ground_waypoint_offset_radius")}###ground_waypoint_offset_radius", ref GroundWaypointOffsetRadius, 0.5f, 6.0f, "%.2f"))
                    NotifyModified();
            }
        }

        ImGui.Separator();
        if (ImGui.Checkbox($"{Loc.T("config.use_custom_navmesh")}###use_custom_navmesh", ref UseCustomNavmeshSettings))
            NotifyModified();
        ImGuiComponents.HelpMarker(Loc.T("config.use_custom_navmesh.help"));

        using (ImRaii.Disabled(!UseCustomNavmeshSettings))
        {
            if (ImGui.Checkbox($"{Loc.T("config.preserve_territory_customizations")}###preserve_territory_customizations", ref PreserveTerritoryCustomizations))
                NotifyModified();
            ImGuiComponents.HelpMarker(Loc.T("config.preserve_territory_customizations.help"));
        }

        using (ImRaii.Disabled(!UseCustomNavmeshSettings))
        {
            if (ImGui.Button($"{Loc.T("config.restore_defaults")}###restore_defaults"))
                ResetCustomNavmeshSettings();
        }

        if (manager != null)
        {
            var busy = manager.LoadTaskProgress >= 0;
            using (ImRaii.Disabled(busy))
            {
                ImGui.SameLine();
                if (ImGui.Button($"{Loc.T("config.rebuild_current")}###rebuild_current"))
                    manager.Reload(false);
                ImGui.SameLine();
                if (ImGui.Button($"{Loc.T("config.clear_cache_rebuild")}###clear_cache_rebuild"))
                    manager.ClearAllCacheAndRebuild();
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(Loc.T("config.clear_cache_rebuild.tooltip"));
        }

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
            SanitizeRandomizationSettings();
        }
        catch (Exception e)
        {
            Service.Log.Error($"Failed to load config from {file.FullName}: {e}");
        }
    }

    public void SanitizeRandomizationSettings()
    {
        ReplanMinMs = Math.Clamp(ReplanMinMs, 500, 30_000);
        ReplanMaxMs = Math.Clamp(ReplanMaxMs, ReplanMinMs, 30_000);
        GroundCostNoiseStrength = Math.Clamp(GroundCostNoiseStrength, 0.05f, 3.0f);
        GroundWaypointOffsetRadius = Math.Clamp(GroundWaypointOffsetRadius, 0.5f, 6.0f);
    }

    private static JObject ConvertConfig(JObject payload, int version)
    {
        return payload;
    }
}
