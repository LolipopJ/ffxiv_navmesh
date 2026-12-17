using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Newtonsoft.Json.Linq;
using System;
using System.IO;

namespace Navmesh;

public class Config
{
    private const int _version = 1;

    public bool AutoLoadNavmesh = true;
    public bool EnableDTR = true;
    public bool ShowQueryStatusInDTR = true;
    public bool AlignCameraToMovement;
    public float AlignCameraHeight = -15;
    public bool ShowWaypoints;
    public bool ForceShowGameCollision;
    public bool CancelMoveOnUserInput;
    public bool StopOnStuck = false;
    public float StuckTolerance = 0.05f;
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
        if (ImGui.Checkbox("Automatically load/build navigation data when changing zones", ref AutoLoadNavmesh))
            NotifyModified();
        if (ImGui.Checkbox("Enable DTR bar", ref EnableDTR))
            NotifyModified();
        if (ImGui.Checkbox("Show detailed query status in DTR", ref ShowQueryStatusInDTR))
            NotifyModified();
        if (ImGui.Checkbox("Align camera to movement direction", ref AlignCameraToMovement))
            NotifyModified();
        using (ImRaii.Disabled(!AlignCameraToMovement))
        {
            ImGui.SetNextItemWidth(200);
            if (ImGui.SliderFloat("Camera height (degrees)", ref AlignCameraHeight, -75, 75))
                NotifyModified();
        }
        if (ImGui.Checkbox("Show active waypoints", ref ShowWaypoints))
            NotifyModified();
        if (ImGui.Checkbox("Always visualize game collision", ref ForceShowGameCollision))
            NotifyModified();
        if (ImGui.Checkbox("Cancel current path on player movement input", ref CancelMoveOnUserInput))
            NotifyModified();
        if (ImGui.Checkbox("Stop pathing when stuck", ref StopOnStuck))
            NotifyModified();

        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderInt("Max cores used during mesh build", ref BuildMaxCores, -8, realMaxCores))
            NotifyModified();
        ImGuiComponents.HelpMarker("0 = use all available; positive number = use that many cores; negative number = leave that many cores idle");

        if (StopOnStuck)
        {
            if (ImGui.SliderFloat("Stuck tolerance (yalms/second)", ref StuckTolerance, 0.5f, 3f))
                NotifyModified();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("The minimum distance the object must move each frame to avoid being considered stuck.");

            if (ImGui.SliderInt("Stuck timeout (ms)", ref StuckTimeoutMs, 100, 10_000))
                NotifyModified();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How long you can remain under the stuck threshold before stopping.");

            if (ImGui.Checkbox("Retry pathing after stop", ref RetryOnStuck))
                NotifyModified();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("If enabled, the agent will attempt to re-path after being considered stuck.");
        }

        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat("Randomness Multiplier", ref RandomnessMultiplier, 0f, 1.0f, "%.2f"))
            NotifyModified();
        ImGuiComponents.HelpMarker("Controls random cost weighting during flying (voxel) pathfinding.");

        ImGui.Separator();
        if (ImGui.Checkbox("Enable periodic random replanning", ref EnableRandomReplan))
            NotifyModified();
        ImGuiComponents.HelpMarker("Periodically recalculates the path to the same destination in the background and seamlessly swaps waypoints without stopping movement or interrupting Path.IsRunning.");

        if (EnableRandomReplan)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderInt("Replan min interval (ms)", ref ReplanMinMs, 500, 30_000))
                {
                    if (ReplanMaxMs < ReplanMinMs)
                        ReplanMaxMs = ReplanMinMs;
                    NotifyModified();
                }
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderInt("Replan max interval (ms)", ref ReplanMaxMs, 500, 30_000))
                {
                    if (ReplanMinMs > ReplanMaxMs)
                        ReplanMinMs = ReplanMaxMs;
                    NotifyModified();
                }
                if (ImGui.Checkbox("Also replan manual Path.MoveTo routes", ref ReplanTakeOverManualPath))
                    NotifyModified();
                ImGuiComponents.HelpMarker("By default only SimpleMove and /vnav routes are replanned. Enable this to also replan custom waypoint lists passed via Path.MoveTo.");
            }
        }

        if (ImGui.Checkbox("Ground perturbation: polygon edge cost randomization (Scheme A)", ref EnableGroundCostNoise))
            NotifyModified();
        ImGuiComponents.HelpMarker("Adds deterministic per-query random cost fluctuation to ground navmesh polygons so each pathfind/replan picks slightly varied corridors.");

        if (EnableGroundCostNoise)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderFloat("Polygon cost noise strength", ref GroundCostNoiseStrength, 0.05f, 3.0f, "%.2f"))
                    NotifyModified();
            }
        }

        if (ImGui.Checkbox("Ground perturbation: intermediate waypoint offset (Scheme B)", ref EnableGroundWaypointOffset))
            NotifyModified();
        ImGuiComponents.HelpMarker("Samples a valid nearby navmesh relay point ahead on the current ground path before continuing to the exact destination.");

        if (EnableGroundWaypointOffset)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(200);
                if (ImGui.SliderFloat("Waypoint offset radius (yalms)", ref GroundWaypointOffsetRadius, 0.5f, 6.0f, "%.2f"))
                    NotifyModified();
            }
        }

        ImGui.Separator();
        if (ImGui.Checkbox("Use custom navmesh properties permanently", ref UseCustomNavmeshSettings))
            NotifyModified();
        ImGuiComponents.HelpMarker("When enabled, all navmeshes are built using the custom properties below. Changing any property automatically invalidates outdated caches on next load or rebuild.");

        using (ImRaii.Disabled(!UseCustomNavmeshSettings))
        {
            if (ImGui.Checkbox("Preserve per-territory customization overrides", ref PreserveTerritoryCustomizations))
                NotifyModified();
            ImGuiComponents.HelpMarker("Keep built-in per-territory fixes (e.g., Limsa Upper Decks AgentRadius, Praetorium/Sirensong Sea LedgeSpans) as delta overrides on top of your custom properties.");
        }

        if (ImGui.Button("Restore default properties"))
            ResetCustomNavmeshSettings();

        if (manager != null)
        {
            var busy = manager.LoadTaskProgress >= 0;
            using (ImRaii.Disabled(busy))
            {
                ImGui.SameLine();
                if (ImGui.Button("Rebuild current zone"))
                    manager.Reload(false);
                ImGui.SameLine();
                if (ImGui.Button("Clear all cache & rebuild current"))
                    manager.ClearAllCacheAndRebuild();
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Deletes all .navmesh files in meshcache/ and immediately rebuilds the current zone. Other zones will automatically rebuild with your settings when entered.");
        }

        if (ImGui.CollapsingHeader("Custom Navmesh Properties"))
        {
            CustomNavmeshSettings ??= new NavmeshSettings();
            if (CustomNavmeshSettings.NumTiles is not { Length: 3 })
                CustomNavmeshSettings.Sanitize();
            using (ImRaii.PushIndent())
            {
                var before = CustomNavmeshSettings.ComputeHash();
                CustomNavmeshSettings.Draw();
                if (CustomNavmeshSettings.ComputeHash() != before)
                    NotifyModified();
            }
        }
    }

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
