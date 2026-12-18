using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Components;
using Navmesh.Localization;
using System;

namespace Navmesh;

public sealed class HumanizationSettings
{
    public bool Local;
    public bool ThirdParty;
    public bool ManualTakeoff;
    public int Naturalness = 70;
    public int Activity = 60;
    public int Stability = 80;
    public int Jump = 50;
    public int Chain = 30;
    public int Sway = 40;
    public int Drift = 50;
    public int Pause = 20;
    public int LongPause;
    public int Seed = Random.Shared.Next();

    private void Generate()
    {
        Seed = Random.Shared.Next();
        Activity = Random.Shared.Next(40, 81);
        Stability = Random.Shared.Next(55, 91);
        Jump = Random.Shared.Next(20, 81);
        Chain = Random.Shared.Next(10, 51);
        Sway = Random.Shared.Next(15, 66);
        Drift = Random.Shared.Next(25, 76);
        Pause = Random.Shared.Next(5, 36);
        LongPause = 0;
    }

    internal bool Draw()
    {
        if (!ImGui.CollapsingHeader(Loc.T("human.title")))
            return false;

        var changed = ImGui.Checkbox(Loc.T("human.local"), ref Local);
        ImGuiComponents.HelpMarker(Loc.T("human.local.help"));
        changed |= ImGui.Checkbox(Loc.T("human.ipc"), ref ThirdParty);
        ImGuiComponents.HelpMarker(Loc.T("human.ipc.help"));
        changed |= ImGui.Checkbox(Loc.T("human.manual"), ref ManualTakeoff);
        ImGuiComponents.HelpMarker(Loc.T("human.manual.help"));

        static bool Slider(string key, ref int value)
        {
            // Negative values preserve the last slider position while disabled.
            var enabled = value > 0;
            var modified = ImGui.Checkbox("##human_" + key, ref enabled);
            if (modified)
                value = value == 0 ? 10 : -value;
            ImGui.SameLine();
            var display = Math.Abs(Math.Clamp(value, -100, 100));
            ImGui.SetNextItemWidth(180);
            if (ImGui.SliderInt(Loc.T("human." + key), ref display, 0, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp))
            {
                value = display;
                modified = true;
            }
            ImGuiComponents.HelpMarker(Loc.T("human." + key + ".help"));
            return modified;
        }

        changed |= Slider("route", ref Naturalness);
        changed |= Slider("activity", ref Activity);
        changed |= Slider("stability", ref Stability);
        changed |= Slider("jump", ref Jump);
        changed |= Slider("chain", ref Chain);
        changed |= Slider("sway", ref Sway);
        changed |= Slider("drift", ref Drift);
        changed |= Slider("pause", ref Pause);
        changed |= Slider("long", ref LongPause);
        if (ImGui.Button(Loc.T("human.generate")))
        {
            Generate();
            changed = true;
        }
        ImGuiComponents.HelpMarker(Loc.T("human.generate.help"));
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("human.reset")))
        {
            Service.Config.Humanization = new() { Local = Local, ThirdParty = ThirdParty, ManualTakeoff = ManualTakeoff };
            changed = true;
        }
        ImGuiComponents.HelpMarker(Loc.T("human.reset.help"));
        return changed;
    }

    internal static HumanizationSettings Create()
    {
        var settings = new HumanizationSettings();
        settings.Generate();
        return settings;
    }
}

internal readonly record struct GroundPolicy(bool ThirdParty, bool Optimize, bool Actions, bool FieldOperation)
{
    internal bool Enabled => Service.Config.NavMode == NavigationMode.Heuristic &&
        (ThirdParty ? Service.Config.Humanization.ThirdParty : Service.Config.Humanization.Local);

    internal static GroundPolicy Start(bool fly, bool ipc, bool suppliedPath = false)
    {
        var policy = new GroundPolicy(ipc, false, false, false);
        if (fly || !policy.Enabled || Service.Condition[ConditionFlag.InCombat])
            return policy;

        var duty = Service.Condition.Any(ConditionFlag.BoundByDuty, ConditionFlag.BoundByDuty56, ConditionFlag.BoundByDuty95);
        var fieldOperation = IsFieldOperation(Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(
            Service.ClientState.TerritoryType)?.TerritoryIntendedUse.RowId);
        return new(ipc, !suppliedPath, !duty || fieldOperation, fieldOperation);
    }

    private static bool IsFieldOperation(uint? intendedUse)
    {
        // Eureka, Bozjan Southern Front / Zadnor, Occult Crescent. Delubrum Reginae has separate uses.
        return intendedUse is 41 or 48 or 61;
    }
}
