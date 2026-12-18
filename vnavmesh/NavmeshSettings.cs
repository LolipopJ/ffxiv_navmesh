using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using DotRecast.Recast;
using Navmesh.Localization;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;

namespace Navmesh;

public enum NavmeshSettingsPreset
{
    Default,
    StableDirect,
    NaturalVariety,
    HighVariety,
}

public class NavmeshSettings
{
    [Flags]
    public enum Filter
    {
        None = 0,
        LowHangingObstacles = 1 << 0,
        LedgeSpans = 1 << 1,
        WalkableLowHeightSpans = 1 << 2,
        Interiors = 1 << 3,
    }

    public float CellSize = 0.25f;
    public float CellHeight = 0.25f;
    public float AgentHeight = 2.0f;
    public float AgentRadius = 0.5f;
    public float AgentMaxClimb = 0.5f;
    public float AgentMaxSlopeDeg = 55f;
    public Filter Filtering = Filter.LowHangingObstacles | Filter.LedgeSpans | Filter.WalkableLowHeightSpans;
    public float RegionMinSize = 8;
    public float RegionMergeSize = 20;
    public RcPartition Partitioning = RcPartition.WATERSHED;
    public float PolyMaxEdgeLen = 12f;
    public float PolyMaxSimplificationError = 1.5f;
    public int PolyMaxVerts = 6;
    public float DetailSampleDist = 6f;
    public float DetailMaxSampleError = 1f;

    public bool GenerateEdgeClimbLinks = false;
    public bool GenerateEdgeJumpLinks = false;
    public float GroundTolerance = 0.3f;
    public float ClimbDownDistance = 0.4f;
    public float ClimbDownMaxHeight = 3.2f;
    public float ClimbDownMinHeight = 1.5f;
    public float EdgeJumpEndDistance = 2f;
    public float EdgeJumpHeight = 1.8f;
    public float EdgeJumpMaxDrop = 500f;
    public float EdgeJumpMinDrop = 1.5f;

    // we assume that bounds are constant -1024 to 1024 along each axis (since that's the quantization range of position in some packets)
    // there is some code that relies on tiling being power-of-2
    // current values mean 128x128x128 L1 tiles -> 16x16x16 L2 tiles -> 2x2x2 voxels
    public int[] NumTiles = [16, 8, 8];


    public const float WorldSize = 2048f;
    public const float MinCellSize = 0.1f;
    public const float MaxCellSize = 1.0f;
    public const float MinCellHeight = 0.1f;
    public const float MaxCellHeight = 1.0f;
    public const int MaxTileCoreVoxels = 2048;
    public const long MaxVoxelizerVoxels = 1L << 28;
    public const int MinPolyMaxVerts = 3;
    public const int MaxPolyMaxVerts = 6;

    private static readonly int[] _numTileOptions = [1, 2, 4, 8, 16, 32];
    public static readonly NavmeshSettings Default = new();
    private static readonly FieldInfo[] _instanceFields = typeof(NavmeshSettings).GetFields(BindingFlags.Public | BindingFlags.Instance);
    private static readonly (NavmeshSettingsPreset Preset, string CanonicalJson)[] _presetCanonicalJsons = BuildPresetCanonicalJsons();

    public NavmeshSettings Clone()
    {
        var copy = (NavmeshSettings)MemberwiseClone();
        copy.NumTiles = NumTiles is { Length: 3 } ? [.. NumTiles] : [.. Default.NumTiles];
        copy.Sanitize();
        return copy;
    }

    public void CopyFrom(NavmeshSettings source)
    {
        foreach (var field in _instanceFields)
        {
            var val = field.GetValue(source);
            if (field.FieldType == typeof(int[]) && val is int[] arr)
                field.SetValue(this, (int[])arr.Clone());
            else
                field.SetValue(this, val);
        }
    }

    public void ApplyPreset(NavmeshSettingsPreset preset)
    {
        CopyFrom(Default);
        switch (preset)
        {
            case NavmeshSettingsPreset.Default:
                break;
            case NavmeshSettingsPreset.StableDirect:
                PolyMaxEdgeLen = 24f;
                RegionMergeSize = 30f;
                NumTiles = [16, 8, 4];
                break;
            case NavmeshSettingsPreset.NaturalVariety:
                PolyMaxEdgeLen = 8f;
                PolyMaxVerts = 4;
                RegionMergeSize = 12f;
                Partitioning = RcPartition.LAYERS;
                NumTiles = [16, 8, 8];
                break;
            case NavmeshSettingsPreset.HighVariety:
                PolyMaxEdgeLen = 5f;
                PolyMaxVerts = 3;
                RegionMinSize = 4f;
                RegionMergeSize = 8f;
                Partitioning = RcPartition.LAYERS;
                NumTiles = [16, 16, 8];
                break;
        }
        Sanitize();
    }

    public NavmeshSettingsPreset? MatchPreset()
    {
        var json = ToCanonicalJson();
        foreach (var (preset, presetJson) in _presetCanonicalJsons)
            if (json == presetJson)
                return preset;
        return null;
    }

    private static (NavmeshSettingsPreset, string)[] BuildPresetCanonicalJsons()
    {
        var presets = Enum.GetValues<NavmeshSettingsPreset>();
        var result = new (NavmeshSettingsPreset, string)[presets.Length];
        for (int i = 0; i < presets.Length; ++i)
        {
            var settings = new NavmeshSettings();
            settings.ApplyPreset(presets[i]);
            result[i] = (presets[i], settings.ToCanonicalJson());
        }
        return result;
    }

    public void Sanitize()
    {
        if (NumTiles is not { Length: 3 })
            NumTiles = [.. Default.NumTiles];
        for (int i = 0; i < 3; ++i)
            NumTiles[i] = SnapPow2TileCount(NumTiles[i], Default.NumTiles[i]);

        while (ComputeVoxelizerVoxels(NumTiles) > MaxVoxelizerVoxels)
        {
            if (NumTiles[2] > 1)
                NumTiles[2] >>= 1;
            else if (NumTiles[1] > 1)
                NumTiles[1] >>= 1;
            else if (NumTiles[0] > 1)
                NumTiles[0] >>= 1;
            else
                break;
        }

        CellSize = SnapCellSizeToTileWidth(ClampFinite(CellSize, MinCellSize, MaxCellSize, Default.CellSize), NumTiles[0]);
        CellHeight = ClampFinite(CellHeight, MinCellHeight, MaxCellHeight, Default.CellHeight);

        AgentHeight = ClampFinite(AgentHeight, 0.1f, 5.0f, Default.AgentHeight);
        if (AgentHeight < CellHeight)
            AgentHeight = CellHeight;

        AgentRadius = ClampFinite(AgentRadius, 0.0f, 5.0f, Default.AgentRadius);

        AgentMaxClimb = ClampFinite(AgentMaxClimb, 0.1f, 5.0f, Default.AgentMaxClimb);
        if (AgentMaxClimb < CellHeight)
            AgentMaxClimb = CellHeight;

        AgentMaxSlopeDeg = ClampFinite(AgentMaxSlopeDeg, 1.0f, 89.0f, Default.AgentMaxSlopeDeg);

        RegionMinSize = ClampFinite(RegionMinSize, 0.0f, 150.0f, Default.RegionMinSize);
        RegionMergeSize = ClampFinite(RegionMergeSize, 0.0f, 150.0f, Default.RegionMergeSize);
        if (RegionMergeSize < RegionMinSize)
            RegionMergeSize = RegionMinSize;

        PolyMaxEdgeLen = ClampFinite(PolyMaxEdgeLen, 0.0f, 50.0f, Default.PolyMaxEdgeLen);
        PolyMaxSimplificationError = ClampFinite(PolyMaxSimplificationError, 0.1f, 3.0f, Default.PolyMaxSimplificationError);
        PolyMaxVerts = Math.Clamp(PolyMaxVerts, MinPolyMaxVerts, MaxPolyMaxVerts);

        DetailSampleDist = ClampFinite(DetailSampleDist, 0.0f, 16.0f, Default.DetailSampleDist);
        if (DetailSampleDist > 0f && DetailSampleDist < 0.9f)
            DetailSampleDist = DetailSampleDist < 0.45f ? 0f : 0.9f;
        DetailMaxSampleError = ClampFinite(DetailMaxSampleError, 0.0f, 16.0f, Default.DetailMaxSampleError);

        GroundTolerance = ClampFinite(GroundTolerance, 0.0f, 50.0f, Default.GroundTolerance);
        ClimbDownDistance = ClampFinite(ClimbDownDistance, 0.0f, 100.0f, Default.ClimbDownDistance);
        ClimbDownMinHeight = ClampFinite(ClimbDownMinHeight, 0.0f, 100.0f, Default.ClimbDownMinHeight);
        ClimbDownMaxHeight = ClampFinite(ClimbDownMaxHeight, 0.0f, 100.0f, Default.ClimbDownMaxHeight);
        if (ClimbDownMaxHeight < ClimbDownMinHeight)
            ClimbDownMaxHeight = ClimbDownMinHeight;

        EdgeJumpEndDistance = ClampFinite(EdgeJumpEndDistance, 0.0f, 100.0f, Default.EdgeJumpEndDistance);
        EdgeJumpHeight = ClampFinite(EdgeJumpHeight, 0.0f, 10.0f, Default.EdgeJumpHeight);
        EdgeJumpMinDrop = ClampFinite(EdgeJumpMinDrop, 0.0f, 100.0f, Default.EdgeJumpMinDrop);
        EdgeJumpMaxDrop = ClampFinite(EdgeJumpMaxDrop, 0.0f, 1000.0f, Default.EdgeJumpMaxDrop);
        if (EdgeJumpMaxDrop < EdgeJumpMinDrop)
            EdgeJumpMaxDrop = EdgeJumpMinDrop;
    }

    public static float SnapCellSizeToTileWidth(float cellSize, int numTilesL1)
    {
        var tileWidth = WorldSize / Math.Clamp(numTilesL1, 1, 32);
        var minVoxels = Math.Max(1, (int)MathF.Ceiling(tileWidth / MaxCellSize - 1e-4f));
        var maxVoxels = Math.Max(minVoxels, Math.Min(MaxTileCoreVoxels, (int)MathF.Floor(tileWidth / MinCellSize + 1e-4f)));

        var clamped = Math.Clamp(cellSize, tileWidth / maxVoxels, tileWidth / minVoxels);
        var exactVoxels = tileWidth / clamped;
        var lowN = Math.Clamp((int)MathF.Floor(exactVoxels), minVoxels, maxVoxels);
        var highN = Math.Clamp((int)MathF.Ceiling(exactVoxels), minVoxels, maxVoxels);

        var lowCs = tileWidth / lowN;
        var highCs = tileWidth / highN;
        return MathF.Abs(lowCs - clamped) <= MathF.Abs(highCs - clamped) ? lowCs : highCs;
    }

    private static float ClampFinite(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static int SnapPow2TileCount(int value, int fallback)
    {
        if (value <= 0)
            return fallback;
        int best = _numTileOptions[0];
        int bestDist = Math.Abs(value - best);
        for (int i = 1; i < _numTileOptions.Length; ++i)
        {
            var opt = _numTileOptions[i];
            var dist = Math.Abs(value - opt);
            if (dist < bestDist)
            {
                best = opt;
                bestDist = dist;
            }
        }
        return best;
    }

    private static long ComputeVoxelizerVoxels(int[] numTiles)
    {
        long nx = (long)numTiles[1] * numTiles[2];
        long ny = (long)numTiles[0] * numTiles[1] * numTiles[2];
        return nx * ny * nx;
    }

    public bool EqualsSettings(NavmeshSettings other) =>
        ReferenceEquals(this, other) || ToCanonicalJson() == other.ToCanonicalJson();

    public NavmeshSettings WithTerritoryOverrides(NavmeshSettings territorySettings)
    {
        var result = Clone();
        if (territorySettings.EqualsSettings(Default))
            return result;

        foreach (var field in _instanceFields)
        {
            var baseVal = field.GetValue(Default);
            var terrVal = field.GetValue(territorySettings);
            if (field.FieldType == typeof(Filter))
            {
                var b = (Filter)baseVal!;
                var t = (Filter)terrVal!;
                if (t != b)
                {
                    var cur = (Filter)field.GetValue(result)!;
                    field.SetValue(result, (cur | (t & ~b)) & ~(b & ~t));
                }
            }
            else if (field.FieldType == typeof(int[]) && baseVal is int[] bArr && terrVal is int[] tArr && field.GetValue(result) is int[] rArr)
            {
                for (int i = 0; i < Math.Min(rArr.Length, Math.Min(bArr.Length, tArr.Length)); ++i)
                    if (tArr[i] != bArr[i])
                        rArr[i] = tArr[i];
            }
            else if (!Equals(terrVal, baseVal))
            {
                field.SetValue(result, terrVal);
            }
        }
        result.Sanitize();
        return result;
    }

    public uint ComputeHash()
    {
        uint hash = 2166136261u;
        foreach (char c in ToCanonicalJson())
            hash = unchecked((hash ^ c) * 16777619u);
        return hash;
    }

    public static int ComputeEffectiveVersion(NavmeshCustomization customization, NavmeshSettings effectiveSettings)
    {
        if (effectiveSettings.EqualsSettings(customization.Settings))
            return customization.Version;

        unchecked
        {
            uint hash = 2166136261u;
            hash = (hash ^ (uint)customization.Version) * 16777619u;
            hash = (hash ^ effectiveSettings.ComputeHash()) * 16777619u;
            int combined = (int)hash;
            return combined == customization.Version ? combined ^ unchecked((int)0x5A5A5A5A) : combined;
        }
    }

    private string ToCanonicalJson() => JsonConvert.SerializeObject(this, Formatting.None);

    public void Draw()
    {
        DrawConfigFloat(ref CellSize, MinCellSize, MaxCellSize, 0.01f, "cell_size", "settings.cell_size", "settings.cell_size.help", format: "%.4f");
        DrawConfigFloat(ref CellHeight, MinCellHeight, MaxCellHeight, 0.01f, "cell_height", "settings.cell_height", "settings.cell_height.help");
        DrawConfigFloat(ref AgentHeight, 0.1f, 5.0f, 0.1f, "agent_height", "settings.agent_height", "settings.agent_height.help");
        DrawConfigFloat(ref AgentRadius, 0.0f, 5.0f, 0.1f, "agent_radius", "settings.agent_radius", "settings.agent_radius.help");
        DrawConfigFloat(ref AgentMaxClimb, 0.1f, 5.0f, 0.1f, "agent_max_climb", "settings.agent_max_climb", "settings.agent_max_climb.help");
        DrawConfigFloat(ref AgentMaxSlopeDeg, 1.0f, 89.0f, 1.0f, "agent_max_slope", "settings.agent_max_slope", "settings.agent_max_slope.help");
        DrawConfigFilteringCombo(ref Filtering, "filtering", "settings.filtering", "settings.filtering.help");
        DrawConfigFloat(ref RegionMinSize, 0.0f, 150.0f, 1.0f, "region_min_size", "settings.region_min_size", "settings.region_min_size.help");
        if (DrawConfigFloat(ref RegionMergeSize, 0.0f, 150.0f, 1.0f, "region_merge_size", "settings.region_merge_size", "settings.region_merge_size.help", sanitize: false))
        {
            if (RegionMergeSize < RegionMinSize)
                RegionMinSize = RegionMergeSize;
            Sanitize();
        }
        DrawConfigPartitioningCombo(ref Partitioning, "partitioning", "settings.partitioning", "settings.partitioning.help");
        DrawConfigFloat(ref PolyMaxEdgeLen, 0.0f, 50.0f, 1.0f, "poly_max_edge_len", "settings.poly_max_edge_len", "settings.poly_max_edge_len.help");
        DrawConfigFloat(ref PolyMaxSimplificationError, 0.1f, 3.0f, 0.1f, "poly_max_simplification_error", "settings.poly_max_simplification_error", "settings.poly_max_simplification_error.help");
        DrawConfigInt(ref PolyMaxVerts, MinPolyMaxVerts, MaxPolyMaxVerts, 1, "poly_max_verts", "settings.poly_max_verts", "settings.poly_max_verts.help");
        DrawConfigFloat(ref DetailSampleDist, 0.0f, 16.0f, 1.0f, "detail_sample_dist", "settings.detail_sample_dist", "settings.detail_sample_dist.help"); // TODO: verify that it's actually in voxels
        DrawConfigFloat(ref DetailMaxSampleError, 0.0f, 16.0f, 1.0f, "detail_max_sample_error", "settings.detail_max_sample_error", "settings.detail_max_sample_error.help"); // TODO: verify that it's actually in voxels
        DrawConfigPow2IntCombo(ref NumTiles[0], "l1_tile_count", "settings.l1_tile_count", "settings.l1_tile_count.help");
        DrawConfigPow2IntCombo(ref NumTiles[1], "l2_tile_count", "settings.l2_tile_count", "settings.l2_tile_count.help");
        DrawConfigPow2IntCombo(ref NumTiles[2], "l3_voxel_count", "settings.l3_voxel_count", "settings.l3_voxel_count.help");

        ImGui.Checkbox($"{Loc.T("settings.generate_edge_climb_links")}###generate_edge_climb_links", ref GenerateEdgeClimbLinks);
        ImGuiComponents.HelpMarker(Loc.T("settings.generate_edge_climb_links.help"));
        ImGui.Checkbox($"{Loc.T("settings.generate_edge_jump_links")}###generate_edge_jump_links", ref GenerateEdgeJumpLinks);
        ImGuiComponents.HelpMarker(Loc.T("settings.generate_edge_jump_links.help"));
        DrawConfigFloat(ref GroundTolerance, 0, 50, 0.1f, "ground_tolerance", "settings.ground_tolerance", "settings.ground_tolerance.help");
        DrawConfigFloat(ref ClimbDownDistance, 0, 100, 0.1f, "climb_down_distance", "settings.climb_down_distance", "settings.climb_down_distance.help");
        if (DrawConfigFloat(ref ClimbDownMaxHeight, 0, 100, 0.5f, "climb_down_max_height", "settings.climb_down_max_height", "settings.climb_down_max_height.help", sanitize: false))
        {
            if (ClimbDownMaxHeight < ClimbDownMinHeight)
                ClimbDownMinHeight = ClimbDownMaxHeight;
            Sanitize();
        }
        DrawConfigFloat(ref ClimbDownMinHeight, 0, 100, 0.5f, "climb_down_min_height", "settings.climb_down_min_height", "settings.climb_down_min_height.help");
        DrawConfigFloat(ref EdgeJumpEndDistance, 0, 100, 0.5f, "edge_jump_end_distance", "settings.edge_jump_end_distance", "settings.edge_jump_end_distance.help");
        DrawConfigFloat(ref EdgeJumpHeight, 0, 10, 0.1f, "edge_jump_height", "settings.edge_jump_height", "settings.edge_jump_height.help");
        if (DrawConfigFloat(ref EdgeJumpMaxDrop, 0, 1000, 1.0f, "edge_jump_max_drop", "settings.edge_jump_max_drop", "settings.edge_jump_max_drop.help", sanitize: false))
        {
            if (EdgeJumpMaxDrop < EdgeJumpMinDrop)
                EdgeJumpMinDrop = EdgeJumpMaxDrop;
            Sanitize();
        }
        DrawConfigFloat(ref EdgeJumpMinDrop, 0, 100, 0.1f, "edge_jump_min_drop", "settings.edge_jump_min_drop", "settings.edge_jump_min_drop.help");
    }

    private bool DrawConfigFloat(ref float value, float min, float max, float increment, string id, string labelKey, string helpKey, string format = "%.3f", bool sanitize = true)
    {
        ImGui.SetNextItemWidth(300);
        var changed = ImGui.InputFloat($"{Loc.T(labelKey)}###{id}", ref value, increment, increment * 10f, format, ImGuiInputTextFlags.EnterReturnsTrue);
        var committed = changed || ImGui.IsItemDeactivatedAfterEdit();
        if (committed)
        {
            value = float.IsFinite(value) ? Math.Clamp(value, min, max) : min;
            if (sanitize)
                Sanitize();
        }
        ImGuiComponents.HelpMarker(Loc.T(helpKey));
        return committed;
    }

    private void DrawConfigInt(ref int value, int min, int max, int increment, string id, string labelKey, string helpKey)
    {
        ImGui.SetNextItemWidth(300);
        var changed = ImGui.InputInt($"{Loc.T(labelKey)}###{id}", ref value, increment, increment * 10, flags: ImGuiInputTextFlags.EnterReturnsTrue);
        if (changed || ImGui.IsItemDeactivatedAfterEdit())
        {
            value = Math.Clamp(value, min, max);
            Sanitize();
        }
        ImGuiComponents.HelpMarker(Loc.T(helpKey));
    }

    private void DrawConfigPow2IntCombo(ref int value, string id, string labelKey, string helpKey)
    {
        ImGui.SetNextItemWidth(300);
        using (var combo = ImRaii.Combo($"{Loc.T(labelKey)}###{id}", value.ToString()))
        {
            if (combo)
            {
                foreach (var opt in _numTileOptions)
                {
                    var selected = opt == value;
                    if (ImGui.Selectable($"{opt}###{id}_{opt}", selected))
                    {
                        value = opt;
                        Sanitize();
                    }
                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }
            }
        }
        ImGuiComponents.HelpMarker(Loc.T(helpKey));
    }

    private void DrawConfigFilteringCombo(ref Filter value, string id, string labelKey, string helpKey)
    {
        ImGui.SetNextItemWidth(300);
        using var combo = ImRaii.Combo($"{Loc.T(labelKey)}###{id}", FormatFilteringPreview(value));
        if (!combo)
        {
            ImGuiComponents.HelpMarker(Loc.T(helpKey));
            return;
        }
        DrawConfigFilteringEnum(ref value, Filter.LowHangingObstacles, "filter_low_hanging", "settings.filtering.low_hanging", "settings.filtering.low_hanging.help");
        DrawConfigFilteringEnum(ref value, Filter.LedgeSpans, "filter_ledge_spans", "settings.filtering.ledge_spans", "settings.filtering.ledge_spans.help");
        DrawConfigFilteringEnum(ref value, Filter.WalkableLowHeightSpans, "filter_low_height", "settings.filtering.low_height", "settings.filtering.low_height.help");
        DrawConfigFilteringEnum(ref value, Filter.Interiors, "filter_interiors", "settings.filtering.interiors", "settings.filtering.interiors.help");
    }

    private static string FormatFilteringPreview(Filter value)
    {
        if (value == Filter.None)
            return Loc.T("settings.filtering.none");
        var parts = new List<string>(4);
        if (value.HasFlag(Filter.LowHangingObstacles))
            parts.Add(Loc.T("settings.filtering.low_hanging"));
        if (value.HasFlag(Filter.LedgeSpans))
            parts.Add(Loc.T("settings.filtering.ledge_spans"));
        if (value.HasFlag(Filter.WalkableLowHeightSpans))
            parts.Add(Loc.T("settings.filtering.low_height"));
        if (value.HasFlag(Filter.Interiors))
            parts.Add(Loc.T("settings.filtering.interiors"));
        return string.Join(", ", parts);
    }

    private void DrawConfigFilteringEnum(ref Filter value, Filter mask, string id, string labelKey, string helpKey)
    {
        bool set = value.HasFlag(mask);
        if (ImGui.Checkbox($"{Loc.T(labelKey)}###{id}", ref set))
            value ^= mask;
        ImGuiComponents.HelpMarker(Loc.T(helpKey));
    }

    private void DrawConfigPartitioningCombo(ref RcPartition value, string id, string labelKey, string helpKey)
    {
        ImGui.SetNextItemWidth(300);
        using var combo = ImRaii.Combo($"{Loc.T(labelKey)}###{id}", value switch
        {
            RcPartition.WATERSHED => Loc.T("settings.partitioning.watershed"),
            RcPartition.MONOTONE => Loc.T("settings.partitioning.monotone"),
            RcPartition.LAYERS => Loc.T("settings.partitioning.layers"),
            _ => "???"
        });
        if (!combo)
        {
            ImGuiComponents.HelpMarker(Loc.T(helpKey));
            return;
        }

        DrawConfigPartitioningEnum(ref value, RcPartition.WATERSHED, "part_watershed", "settings.partitioning.watershed", "settings.partitioning.watershed.help");
        DrawConfigPartitioningEnum(ref value, RcPartition.MONOTONE, "part_monotone", "settings.partitioning.monotone", "settings.partitioning.monotone.help");
        DrawConfigPartitioningEnum(ref value, RcPartition.LAYERS, "part_layers", "settings.partitioning.layers", "settings.partitioning.layers.help");
    }

    private void DrawConfigPartitioningEnum(ref RcPartition value, RcPartition choice, string id, string labelKey, string helpKey)
    {
        if (ImGui.RadioButton($"{Loc.T(labelKey)}###{id}", value.Equals(choice)))
            value = choice;
        ImGuiComponents.HelpMarker(Loc.T(helpKey));
    }
}
