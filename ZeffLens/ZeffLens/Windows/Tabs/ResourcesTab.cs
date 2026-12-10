using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ZeffLens.Diagnostics;
using static ZeffLens.Windows.DiagnosticsWidgets;

namespace ZeffLens.Windows;

internal sealed class ResourcesTab(MemoryDiagnosticsService diagnostics, PluginFilter filter)
{
    private static readonly ConditionalWeakTable<PluginResourceProbeSnapshot, NativeNodeGroup[]> NativeNodeGroups = new();
    private readonly RowView<PluginResourceProbeSnapshot> _resourceRows = new();
    private PluginResourceProbeSnapshot[]? _visibleProbes;
    private PluginResourceProbeSnapshot? _selected;

    public void Draw()
    {
        filter.DrawSearch();
        ImGui.SameLine();
        if (ImGui.Button("Refresh"))
            diagnostics.RequestResourceProbe();

        var (probes, timestamp) = diagnostics.GetResourceView();
        probes = diagnostics.GetPluginVisibility()?.Resources(probes) ?? probes;

        ImGui.SameLine();
        if (diagnostics.ProbePending)
            ImGui.TextDisabled("Refresh queued");
        else if (timestamp is { } updatedAt)
            ImGui.TextDisabled($"Updated {FormatTime(updatedAt)}");

        var rows = _resourceRows.Filter(probes, filter.Text, filter.Matches);
        if (!ReferenceEquals(rows, _visibleProbes))
        {
            _visibleProbes = rows;
            if (_selected is { } selected)
                _selected = Array.Find(rows, row => row.InternalName == selected.InternalName &&
                    row.Generation == selected.Generation && row.ContextId == selected.ContextId);
        }

        if (rows.Length == 0)
        {
            ImGui.TextDisabled("No matching resources.");
            return;
        }

        var height = Math.Clamp(ImGui.GetContentRegionAvail().Y * 0.42f, 160, 300);
        DrawResourceProbeTable(new Vector2(0, height));
        ImGui.Separator();

        if (_selected is not { } probe)
        {
            ImGui.TextDisabled("Select a plugin load for details.");
            return;
        }

        DrawResourceDetails(probe);
    }

    private void DrawResourceDetails(PluginResourceProbeSnapshot probe)
    {
        ImGui.TextUnformatted(probe.Generation > 0 ? $"{probe.InternalName} (gen {probe.Generation})" : probe.InternalName);
        ImGui.SameLine();
        if (ExportButton("Export resource JSON"))
            _ = ReportExport.WriteAsync(diagnostics, probe);

        using var child = ImRaii.Child("##ResourceProbeDetails", Vector2.Zero, true, ImGuiWindowFlags.HorizontalScrollbar);
        if (!child)
            return;

        if (probe.Hooks.Length + probe.NativeNodes.Length + probe.StaticFields.Length + probe.Errors.Length == 0)
            ImGui.TextDisabled("No details recorded for this load.");

        DrawHookProbeDetails(probe);
        DrawNativeNodeProbeDetails(probe);
        DrawStaticFieldProbeDetails(probe);
        DrawProbeErrors(probe);
    }

    private void DrawResourceProbeTable(Vector2 size)
    {
        using var table = ImRaii.Table("##ResourceProbes", 9, ScrollableSortableTableFlags, size);
        if (!table)
            return;

        ImGui.TableSetupColumn("Plugin", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Gen", ImGuiTableColumnFlags.WidthFixed, 38);
        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Hooks", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending, 62);
        ImGui.TableSetupColumn("Enabled", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 68);
        ImGui.TableSetupColumn("Live hooks", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 77);
        ImGui.TableSetupColumn("KTK", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 110);
        ImGui.TableSetupColumn("UI fields", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 68);
        ImGui.TableSetupColumn("Issues", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.PreferSortDescending, 52);
        ImGui.TableHeadersRow();

        var rows = _resourceRows.Sort(static (probe, column) => column switch
        {
            0 => probe.InternalName,
            1 => probe.Generation,
            2 => GetProbeStateRank(probe),
            3 => probe.HookCount,
            4 => probe.EnabledHookCount,
            5 => probe.UndisposedHookCount,
            6 => probe.KtkAllocatedNodeCount,
            7 => probe.NativeUiCandidateCount,
            8 => probe.Errors.Length,
            _ => probe.InternalName,
        });

        DrawClippedRows(rows, DrawResourceRow);
    }

    private void DrawResourceRow(PluginResourceProbeSnapshot probe)
    {
        using var pluginId = ImRaii.PushId(probe.InternalName);
        using var loadId = ImRaii.PushId(probe.ContextId);
        using var generationId = ImRaii.PushId(probe.Generation);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        if (ImGui.Selectable(probe.InternalName, ReferenceEquals(_selected, probe)))
            _selected = probe;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(probe.Name);

        DrawTableCell(probe.Generation > 0 ? probe.Generation.ToString() : "—");
        DrawTableCell(probe.IsRetiredContext ? "Old load" : probe.IsLoaded ? "Loaded" : "—");
        DrawTableCell(ReloadSummary.FormatCount(probe, probe.HookCount));
        DrawTableCell(ReloadSummary.FormatCount(probe, probe.EnabledHookCount));

        ImGui.TableNextColumn();
        var liveColor = probe.IsRetiredContext && probe.UndisposedHookCount > 0 ? WarningColor : NeutralColor;
        ImGui.TextColored(liveColor, ReloadSummary.FormatCount(probe, probe.UndisposedHookCount));

        ImGui.TableNextColumn();
        var ktkColor = probe.IsRetiredContext && probe.KtkAllocatedNodeCount + probe.KtkCreatedNodeCount + probe.KtkCreatedAddonCount > 0
            ? WarningColor : NeutralColor;
        var allocations = ReloadSummary.FormatCount(probe, probe.KtkAllocatedNodeCount, KamiRegistries.Allocations);
        var nodes = ReloadSummary.FormatCount(probe, probe.KtkCreatedNodeCount, KamiRegistries.Nodes);
        var addons = ReloadSummary.FormatCount(probe, probe.KtkCreatedAddonCount, KamiRegistries.Addons);
        ImGui.TextColored(ktkColor, $"{allocations} / {nodes} / {addons}");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("KamiToolKit allocations / nodes / addons. — unavailable, + partial.");

        DrawTableCell(probe.StaticFields.Length > 0 ? probe.NativeUiCandidateCount.ToString() : "—");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{probe.StaticDisposableFieldCount} disposable static fields");

        ImGui.TableNextColumn();
        ImGui.TextColored(probe.Errors.Length > 0 ? WarningColor : NeutralColor, probe.Errors.Length.ToString());
        if (ImGui.IsItemHovered() && probe.Errors.Length > 0)
            ImGui.SetTooltip(string.Join("\n", probe.Errors.Take(12)));
    }

    internal static void DrawNativeNodeProbeDetails(PluginResourceProbeSnapshot probe, bool showAll = false)
    {
        if (probe.NativeNodes.Length == 0)
            return;

        if (probe.IsRetiredContext && probe.KtkAllocatedNodeCount > 0)
            ImGui.TextColored(WarningColor, "Native allocation entries remain after unload.");
        else if (probe.IsRetiredContext)
            ImGui.TextColored(WarningColor, "Managed registry entries remain after unload.");

        ImGui.TextUnformatted($"{probe.KtkAllocatedNodeCount} allocations, {probe.KtkCreatedNodeCount} registered nodes, {probe.KtkCreatedAddonCount} addons");
        var entries = probe.KtkAllocatedNodeCount + probe.KtkCreatedNodeCount + probe.KtkCreatedAddonCount;
        if (probe.NativeNodes.Length < entries)
            ImGui.TextDisabled($"Details shown for {probe.NativeNodes.Length} of {entries} registry entries.");

        var groups = NativeNodeGroups.GetValue(probe, BuildNativeNodeGroups);
        var groupCount = showAll ? groups.Length : Math.Min(groups.Length, 80);
        for (var index = 0; index < groupCount; index++)
        {
            var group = groups[index];
            using var open = ImRaii.TreeNode(group.Label);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(group.Tooltip);

            if (!open)
                continue;

            var count = showAll ? group.Addresses.Length : Math.Min(group.Addresses.Length, 30);
            for (var row = 0; row < count; row++)
                ImGui.TextColored(group.Color, group.Addresses[row]);

            if (count < group.Addresses.Length)
                ImGui.TextColored(NeutralColor, $"... {group.Addresses.Length - count} more");
        }
    }

    private static NativeNodeGroup[] BuildNativeNodeGroups(PluginResourceProbeSnapshot probe)
        => probe.NativeNodes
            .GroupBy(node => (node.TrackerName, node.NodeType, node.IsDisposed, node.IsAddonRootNode, node.IsOverlayAddon, node.InternalName))
            .OrderBy(group => group.Key.TrackerName, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(group => group.Count())
            .ThenBy(group => group.Key.NodeType, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                var name = string.IsNullOrWhiteSpace(first.InternalName) ? string.Empty : $" {first.InternalName}";
                var color = probe.IsRetiredContext && (first.TrackerName == "AllocatedNodes" || first.IsDisposed == false)
                    ? WarningColor : NeutralColor;
                var label = $"{group.Count()}x {TrackerDisplayName(first.TrackerName)}: {ShortTypeName(first.NodeType)}{name} disposed={first.IsDisposed?.ToString() ?? "?"}" +
                    $"##native-node-group-{probe.ContextId}-{probe.Generation}-{group.Key}";
                var tooltip = $"{first.TrackerName}\n{first.NodeType}\n{first.AssemblyName}\naddon root: {first.IsAddonRootNode?.ToString() ?? "?"}\noverlay addon: {first.IsOverlayAddon?.ToString() ?? "?"}";
                var addresses = group.Select(node => string.IsNullOrWhiteSpace(node.Address) ? "(no address)" : node.Address).ToArray();
                return new NativeNodeGroup(label, tooltip, color, addresses);
            })
            .ToArray();

    private sealed record NativeNodeGroup(string Label, string Tooltip, Vector4 Color, string[] Addresses);

    internal static void DrawHookProbeDetails(PluginResourceProbeSnapshot probe, IReadOnlySet<Guid>? before = null, bool showAll = false)
    {
        if (probe.Hooks.Length == 0)
        {
            return;
        }

        ImGui.TextUnformatted("Hooks");
        foreach (var hook in probe.Hooks.Take(showAll ? int.MaxValue : 40))
        {
            var color = probe.IsRetiredContext && hook.IsDisposed == false ? WarningColor : NeutralColor;
            var seen = hook.RegistryId is { } id && before?.Contains(id) == true ? " (seen before)" : string.Empty;
            ImGui.TextColored(color, $"{hook.Address} {hook.BackendName} enabled={hook.IsEnabled?.ToString() ?? "?"} disposed={hook.IsDisposed?.ToString() ?? "?"}{seen}");
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip($"{hook.HookType}\n{hook.DelegateType}\n{hook.AssemblyName}");
            }
        }
        if (!showAll && probe.Hooks.Length > 40)
            ImGui.TextDisabled($"Showing 40 of {probe.Hooks.Length}. Export JSON for the full list.");
    }

    internal static void DrawStaticFieldProbeDetails(PluginResourceProbeSnapshot probe)
    {
        if (probe.StaticFields.Length == 0)
        {
            return;
        }

        ImGui.TextUnformatted("Static field declarations");
        foreach (var field in probe.StaticFields.Take(80))
        {
            ImGui.TextUnformatted($"{field.DeclaringType}.{field.FieldName}: {field.FieldType}");
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip($"{field.AssemblyName}\nfield type: {field.FieldType}\nnative UI candidate: {field.IsNativeUiCandidate}");
            }
        }
    }

    internal static void DrawProbeErrors(PluginResourceProbeSnapshot probe)
    {
        if (probe.Errors.Length == 0)
        {
            return;
        }

        ImGui.TextUnformatted("Scan errors");
        foreach (var error in probe.Errors.Take(20))
        {
            ImGui.TextColored(WarningColor, error);
        }
    }

    private static string ShortTypeName(string typeName)
    {
        var lastDot = typeName.LastIndexOf('.');
        return lastDot < 0 || lastDot == typeName.Length - 1
                   ? typeName
                   : typeName[(lastDot + 1)..];
    }

    private static string TrackerDisplayName(string trackerName)
        => trackerName switch
        {
            "AllocatedNodes" => "native allocation",
            "CreatedNodes" => "managed node",
            "CreatedAddons" => "managed addon",
            _ => trackerName,
        };
}
