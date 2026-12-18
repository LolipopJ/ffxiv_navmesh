using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Navmesh.Localization;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Numerics;

namespace Navmesh;

public enum RandomizationPreset
{
    Default,
    DailyBalanced,
    MaxVariety,
    HighFreqIpc,
    TightCorridors,
    PeriodicReplan,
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
    public float RandomnessMultiplier = 0f;
    public bool EnableRandomReplan = false;
    public int ReplanMinMs = 3000;
    public int ReplanMaxMs = 6000;
    public bool ReplanTakeOverManualPath = false;
    public bool EnableGroundCostNoise = false;
    public float GroundCostNoiseStrength = 0.65f;
    public bool EnableGroundWaypointOffset = false;
    public float GroundWaypointOffsetRadius = 2.5f;
    public bool ApplyPerturbationToIpcPathfind = true;
    public bool EnableGroundCornerClearance = false;
    public float GroundCornerClearanceMax = 0.65f;
    public bool EnableFlyingAltitudeBias = false;
    public float FlyingAltitudeBiasMax = 8.0f;
    public bool EnableIntermediateCornerCut = false;
    public float IntermediateCornerCutRadius = 0.75f;
    public bool EnableLookaheadSteering = false;
    public float LookaheadDistance = 2.5f;
    public bool EnableTurnSmoothing = false;
    public float TurnSmoothSpeedDeg = 540f;
    public int BuildMaxCores = 1;
    public bool UseCustomNavmeshSettings = false;
    public bool PreserveTerritoryCustomizations = true;
    public NavmeshSettings CustomNavmeshSettings = new();

    private static readonly int realMaxCores = Environment.ProcessorCount;

    internal int Revision { get; private set; }
    private int _activeNavmeshPresetRev = -1;
    private NavmeshSettingsPreset? _activeNavmeshPreset;
    private static readonly (RandomizationPreset Preset, Config Template)[] _randomizationPresetTemplates = BuildRandomizationPresetTemplates();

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
                DrawRandomizationPresets();

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.TextDisabled(Loc.T("config.randomization_section.general"));

                if (ImGui.Checkbox($"{Loc.T("config.apply_perturbation_to_ipc")}###apply_perturbation_to_ipc", ref ApplyPerturbationToIpcPathfind))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.apply_perturbation_to_ipc.help"));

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
                        ImGuiComponents.HelpMarker(Loc.T("config.replan_min_ms.help"));
                        ImGui.SetNextItemWidth(200);
                        if (ImGui.SliderInt($"{Loc.T("config.replan_max_ms")}###replan_max_ms", ref ReplanMaxMs, 500, 30_000))
                        {
                            if (ReplanMinMs > ReplanMaxMs)
                                ReplanMinMs = ReplanMaxMs;
                            NotifyModified();
                        }
                        ImGuiComponents.HelpMarker(Loc.T("config.replan_max_ms.help"));
                        if (ImGui.Checkbox($"{Loc.T("config.replan_take_over_manual")}###replan_take_over_manual", ref ReplanTakeOverManualPath))
                            NotifyModified();
                        ImGuiComponents.HelpMarker(Loc.T("config.replan_take_over_manual.help"));
                    }
                }

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.TextDisabled(Loc.T("config.randomization_section.ground"));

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
                        ImGuiComponents.HelpMarker(Loc.T("config.ground_cost_noise_strength.help"));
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
                        ImGuiComponents.HelpMarker(Loc.T("config.ground_waypoint_offset_radius.help"));
                    }
                }

                if (ImGui.Checkbox($"{Loc.T("config.enable_ground_corner_clearance")}###enable_ground_corner_clearance", ref EnableGroundCornerClearance))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.enable_ground_corner_clearance.help"));

                if (EnableGroundCornerClearance)
                {
                    using (ImRaii.PushIndent())
                    {
                        ImGui.SetNextItemWidth(200);
                        if (ImGui.SliderFloat($"{Loc.T("config.ground_corner_clearance_max")}###ground_corner_clearance_max", ref GroundCornerClearanceMax, 0.2f, 2.0f, "%.2f"))
                            NotifyModified();
                        ImGuiComponents.HelpMarker(Loc.T("config.ground_corner_clearance_max.help"));
                    }
                }

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.TextDisabled(Loc.T("config.randomization_section.flying"));

                if (ImGui.Checkbox($"{Loc.T("config.enable_flying_altitude_bias")}###enable_flying_altitude_bias", ref EnableFlyingAltitudeBias))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.enable_flying_altitude_bias.help"));

                if (EnableFlyingAltitudeBias)
                {
                    using (ImRaii.PushIndent())
                    {
                        ImGui.SetNextItemWidth(200);
                        if (ImGui.SliderFloat($"{Loc.T("config.flying_altitude_bias_max")}###flying_altitude_bias_max", ref FlyingAltitudeBiasMax, 1.0f, 25.0f, "%.1f"))
                            NotifyModified();
                        ImGuiComponents.HelpMarker(Loc.T("config.flying_altitude_bias_max.help"));
                    }
                }

                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderFloat($"{Loc.T("config.randomness_multiplier")}###randomness_multiplier", ref RandomnessMultiplier, 0f, 1.0f, "%.2f"))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.randomness_multiplier.help"));

                ImGui.Spacing();
                ImGui.Separator();
                ImGui.TextDisabled(Loc.T("config.randomization_section.smoothing"));

                if (ImGui.Checkbox($"{Loc.T("config.enable_lookahead_steering")}###enable_lookahead_steering", ref EnableLookaheadSteering))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.enable_lookahead_steering.help"));

                if (EnableLookaheadSteering)
                {
                    using (ImRaii.PushIndent())
                    {
                        ImGui.SetNextItemWidth(200);
                        if (ImGui.SliderFloat($"{Loc.T("config.lookahead_distance")}###lookahead_distance", ref LookaheadDistance, 0.5f, 6.0f, "%.2f"))
                            NotifyModified();
                        ImGuiComponents.HelpMarker(Loc.T("config.lookahead_distance.help"));
                    }
                }

                if (ImGui.Checkbox($"{Loc.T("config.enable_turn_smoothing")}###enable_turn_smoothing", ref EnableTurnSmoothing))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.enable_turn_smoothing.help"));

                if (EnableTurnSmoothing)
                {
                    using (ImRaii.PushIndent())
                    {
                        ImGui.SetNextItemWidth(200);
                        if (ImGui.SliderFloat($"{Loc.T("config.turn_smooth_speed_deg")}###turn_smooth_speed_deg", ref TurnSmoothSpeedDeg, 180f, 1080f, "%.0f"))
                            NotifyModified();
                        ImGuiComponents.HelpMarker(Loc.T("config.turn_smooth_speed_deg.help"));
                    }
                }

                if (ImGui.Checkbox($"{Loc.T("config.enable_intermediate_corner_cut")}###enable_intermediate_corner_cut", ref EnableIntermediateCornerCut))
                    NotifyModified();
                ImGuiComponents.HelpMarker(Loc.T("config.enable_intermediate_corner_cut.help"));

                if (EnableIntermediateCornerCut)
                {
                    using (ImRaii.PushIndent())
                    {
                        ImGui.SetNextItemWidth(200);
                        if (ImGui.SliderFloat($"{Loc.T("config.intermediate_corner_cut_radius")}###intermediate_corner_cut_radius", ref IntermediateCornerCutRadius, 0.3f, 1.5f, "%.2f"))
                            NotifyModified();
                        ImGuiComponents.HelpMarker(Loc.T("config.intermediate_corner_cut_radius.help"));
                    }
                }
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
            SanitizeRandomizationSettings();
            Revision++;
        }
        catch (Exception e)
        {
            Service.Log.Error($"Failed to load config from {file.FullName}: {e}");
        }
    }

    public void ApplyRandomizationPreset(RandomizationPreset preset)
    {
        // Reset all randomization & smoothing fields to defaults first
        RandomnessMultiplier = 0f;
        EnableRandomReplan = false;
        ReplanMinMs = 3000;
        ReplanMaxMs = 6000;
        ReplanTakeOverManualPath = false;
        EnableGroundCostNoise = false;
        GroundCostNoiseStrength = 0.65f;
        EnableGroundWaypointOffset = false;
        GroundWaypointOffsetRadius = 2.5f;
        ApplyPerturbationToIpcPathfind = true;
        EnableGroundCornerClearance = false;
        GroundCornerClearanceMax = 0.65f;
        EnableFlyingAltitudeBias = false;
        FlyingAltitudeBiasMax = 8.0f;
        EnableIntermediateCornerCut = false;
        IntermediateCornerCutRadius = 0.75f;
        EnableLookaheadSteering = false;
        LookaheadDistance = 2.5f;
        EnableTurnSmoothing = false;
        TurnSmoothSpeedDeg = 540f;

        switch (preset)
        {
            case RandomizationPreset.Default:
                break;
            case RandomizationPreset.DailyBalanced:
                ApplyDailyBalancedPreset();
                break;
            case RandomizationPreset.MaxVariety:
                EnableGroundCostNoise = true;
                GroundCostNoiseStrength = 1.2f;
                EnableGroundWaypointOffset = true;
                GroundWaypointOffsetRadius = 3.5f;
                EnableGroundCornerClearance = true;
                GroundCornerClearanceMax = 0.8f;
                EnableFlyingAltitudeBias = true;
                FlyingAltitudeBiasMax = 12.0f;
                RandomnessMultiplier = 1.0f;
                EnableLookaheadSteering = true;
                LookaheadDistance = 2.5f;
                EnableTurnSmoothing = true;
                TurnSmoothSpeedDeg = 540f;
                break;
            case RandomizationPreset.HighFreqIpc:
                ApplyPerturbationToIpcPathfind = false;
                EnableGroundCornerClearance = true;
                GroundCornerClearanceMax = 0.6f;
                EnableFlyingAltitudeBias = true;
                FlyingAltitudeBiasMax = 8.0f;
                RandomnessMultiplier = 0.5f;
                EnableLookaheadSteering = true;
                LookaheadDistance = 2.5f;
                EnableTurnSmoothing = true;
                TurnSmoothSpeedDeg = 540f;
                break;
            case RandomizationPreset.TightCorridors:
                ApplyPerturbationToIpcPathfind = false;
                EnableGroundCornerClearance = true;
                GroundCornerClearanceMax = 0.45f;
                RandomnessMultiplier = 0f;
                EnableLookaheadSteering = true;
                LookaheadDistance = 1.25f;
                EnableTurnSmoothing = true;
                TurnSmoothSpeedDeg = 720f;
                break;
            case RandomizationPreset.PeriodicReplan:
                ApplyDailyBalancedPreset();
                EnableRandomReplan = true;
                ReplanMinMs = 3000;
                ReplanMaxMs = 6000;
                ReplanTakeOverManualPath = false;
                break;
        }

        SanitizeRandomizationSettings();
        NotifyModified();
    }

    private void ApplyDailyBalancedPreset()
    {
        EnableGroundCostNoise = true;
        GroundCostNoiseStrength = 0.65f;
        EnableGroundCornerClearance = true;
        GroundCornerClearanceMax = 0.65f;
        EnableFlyingAltitudeBias = true;
        FlyingAltitudeBiasMax = 8.0f;
        RandomnessMultiplier = 0.7f;
        EnableLookaheadSteering = true;
        LookaheadDistance = 2.5f;
        EnableTurnSmoothing = true;
        TurnSmoothSpeedDeg = 540f;
    }

    public RandomizationPreset? GetActiveRandomizationPreset()
    {
        foreach (var (preset, template) in _randomizationPresetTemplates)
            if (MatchesRandomizationTemplate(template))
                return preset;
        return null;
    }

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

    private static (RandomizationPreset, Config)[] BuildRandomizationPresetTemplates()
    {
        var presets = Enum.GetValues<RandomizationPreset>();
        var result = new (RandomizationPreset, Config)[presets.Length];
        for (int i = 0; i < presets.Length; ++i)
        {
            var cfg = new Config();
            cfg.ApplyRandomizationPreset(presets[i]);
            result[i] = (presets[i], cfg);
        }
        return result;
    }

    private bool MatchesRandomizationTemplate(Config t)
    {
        static bool FloatEq(float a, float b) => MathF.Abs(a - b) < 1e-4f;
        if (!FloatEq(RandomnessMultiplier, t.RandomnessMultiplier) ||
            ApplyPerturbationToIpcPathfind != t.ApplyPerturbationToIpcPathfind ||
            EnableRandomReplan != t.EnableRandomReplan ||
            EnableGroundCostNoise != t.EnableGroundCostNoise ||
            EnableGroundWaypointOffset != t.EnableGroundWaypointOffset ||
            EnableGroundCornerClearance != t.EnableGroundCornerClearance ||
            EnableFlyingAltitudeBias != t.EnableFlyingAltitudeBias ||
            EnableIntermediateCornerCut != t.EnableIntermediateCornerCut ||
            EnableLookaheadSteering != t.EnableLookaheadSteering ||
            EnableTurnSmoothing != t.EnableTurnSmoothing)
            return false;
        if (EnableRandomReplan && (ReplanMinMs != t.ReplanMinMs || ReplanMaxMs != t.ReplanMaxMs || ReplanTakeOverManualPath != t.ReplanTakeOverManualPath))
            return false;
        if (EnableGroundCostNoise && !FloatEq(GroundCostNoiseStrength, t.GroundCostNoiseStrength))
            return false;
        if (EnableGroundWaypointOffset && !FloatEq(GroundWaypointOffsetRadius, t.GroundWaypointOffsetRadius))
            return false;
        if (EnableGroundCornerClearance && !FloatEq(GroundCornerClearanceMax, t.GroundCornerClearanceMax))
            return false;
        if (EnableFlyingAltitudeBias && !FloatEq(FlyingAltitudeBiasMax, t.FlyingAltitudeBiasMax))
            return false;
        if (EnableIntermediateCornerCut && !FloatEq(IntermediateCornerCutRadius, t.IntermediateCornerCutRadius))
            return false;
        if (EnableLookaheadSteering && !FloatEq(LookaheadDistance, t.LookaheadDistance))
            return false;
        if (EnableTurnSmoothing && !FloatEq(TurnSmoothSpeedDeg, t.TurnSmoothSpeedDeg))
            return false;
        return true;
    }

    private void DrawRandomizationPresets()
    {
        ImGui.TextUnformatted(Loc.T("config.randomization_presets"));
        ImGuiComponents.HelpMarker(Loc.T("config.randomization_presets.help"));

        var active = GetActiveRandomizationPreset();
        DrawPresetButton(RandomizationPreset.Default, "config.preset.default", "config.preset.default.tooltip", "preset_default", active == RandomizationPreset.Default);
        ImGui.SameLine();
        DrawPresetButton(RandomizationPreset.DailyBalanced, "config.preset.daily", "config.preset.daily.tooltip", "preset_daily", active == RandomizationPreset.DailyBalanced);
        ImGui.SameLine();
        DrawPresetButton(RandomizationPreset.MaxVariety, "config.preset.max_variety", "config.preset.max_variety.tooltip", "preset_max_variety", active == RandomizationPreset.MaxVariety);

        DrawPresetButton(RandomizationPreset.HighFreqIpc, "config.preset.high_freq_ipc", "config.preset.high_freq_ipc.tooltip", "preset_high_freq_ipc", active == RandomizationPreset.HighFreqIpc);
        ImGui.SameLine();
        DrawPresetButton(RandomizationPreset.TightCorridors, "config.preset.tight_corridors", "config.preset.tight_corridors.tooltip", "preset_tight_corridors", active == RandomizationPreset.TightCorridors);
        ImGui.SameLine();
        DrawPresetButton(RandomizationPreset.PeriodicReplan, "config.preset.periodic_replan", "config.preset.periodic_replan.tooltip", "preset_periodic_replan", active == RandomizationPreset.PeriodicReplan);
    }

    private void DrawPresetButton(RandomizationPreset preset, string labelKey, string tooltipKey, string id, bool isActive)
    {
        if (DrawSelectablePresetButton(labelKey, tooltipKey, id, isActive))
            ApplyRandomizationPreset(preset);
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

    public void SanitizeRandomizationSettings()
    {
        RandomnessMultiplier = float.IsFinite(RandomnessMultiplier) ? Math.Clamp(RandomnessMultiplier, 0f, 1.0f) : 0f;
        ReplanMinMs = Math.Clamp(ReplanMinMs, 500, 30_000);
        ReplanMaxMs = Math.Clamp(ReplanMaxMs, ReplanMinMs, 30_000);
        GroundCostNoiseStrength = float.IsFinite(GroundCostNoiseStrength) ? Math.Clamp(GroundCostNoiseStrength, 0.05f, 3.0f) : 0.65f;
        GroundWaypointOffsetRadius = float.IsFinite(GroundWaypointOffsetRadius) ? Math.Clamp(GroundWaypointOffsetRadius, 0.5f, 6.0f) : 2.5f;
        GroundCornerClearanceMax = float.IsFinite(GroundCornerClearanceMax) ? Math.Clamp(GroundCornerClearanceMax, 0.2f, 2.0f) : 0.65f;
        FlyingAltitudeBiasMax = float.IsFinite(FlyingAltitudeBiasMax) ? Math.Clamp(FlyingAltitudeBiasMax, 1.0f, 25.0f) : 8.0f;
        IntermediateCornerCutRadius = float.IsFinite(IntermediateCornerCutRadius) ? Math.Clamp(IntermediateCornerCutRadius, 0.3f, 1.5f) : 0.75f;
        LookaheadDistance = float.IsFinite(LookaheadDistance) ? Math.Clamp(LookaheadDistance, 0.5f, 6.0f) : 2.5f;
        TurnSmoothSpeedDeg = float.IsFinite(TurnSmoothSpeedDeg) ? Math.Clamp(TurnSmoothSpeedDeg, 180f, 1080f) : 540f;
    }

    private static JObject ConvertConfig(JObject payload, int version)
    {
        return payload;
    }
}
