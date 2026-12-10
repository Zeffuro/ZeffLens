using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ZeffLens.Diagnostics;
using static ZeffLens.Windows.DiagnosticsWidgets;

namespace ZeffLens.Windows;

internal sealed class ManagedHeapView(MemoryDiagnosticsService diagnostics)
{
    private ManagedHeapCapture? _capture;
    private ManagedHeapCapture? _baseline;
    private HeapRow[] _rows = [];
    private HeapLoad? _selected;
    private bool _openRequested;

    internal void Open(HeapLoad load, bool findRoots)
    {
        _selected = load;
        _openRequested = true;
        if (findRoots && diagnostics.CanRunMemoryAction && diagnostics.GetPluginVisibility() is null)
            diagnostics.ManagedProfiles.StartHeap(load);
    }

    public void Draw()
    {
        if (_openRequested)
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);

        var expanded = ImGui.CollapsingHeader("Managed heap by plugin");
        if (_openRequested)
        {
            _openRequested = false;
            ImGui.SetScrollHereY(0);
        }
        if (!expanded)
            return;

        var (capture, baseline, running, error) = diagnostics.ManagedProfiles.ReadHeap();
        var visibility = diagnostics.GetPluginVisibility();
        capture = visibility?.Heap(capture) ?? capture;
        baseline = visibility?.Heap(baseline) ?? baseline;

        using (ImRaii.Disabled(!diagnostics.CanRunMemoryAction))
        {
            if (ImGui.Button("Capture managed heap"))
                diagnostics.ManagedProfiles.StartHeap();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("The snapshot can briefly pause the game and temporarily use more memory.");

        if (running)
        {
            ImGui.SameLine();
            if (ImGui.Button("Cancel heap capture"))
                diagnostics.ManagedProfiles.Cancel();
            ImGui.TextDisabled("Capturing managed heap…");
        }

        if (error is not null)
            ImGui.TextColored(WarningColor, error);
        if (capture is null)
            return;

        ImGui.SameLine();
        if (ImGui.Button("Set heap baseline"))
            diagnostics.ManagedProfiles.SetHeapBaseline();
        if (baseline is not null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Clear heap baseline"))
                diagnostics.ManagedProfiles.SetHeapBaseline(clear: true);
        }
        ImGui.SameLine();
        if (ExportButton("Export heap JSON"))
            _ = ReportExport.WriteAsync(diagnostics, capture, baseline);

        ImGui.TextDisabled($"Captured {FormatTime(capture.TimestampUtc)}, {capture.ResolvedModules:N0} of {capture.RequestedModules:N0} plugin modules");
        if (baseline is not null)
        {
            ImGui.TextDisabled($"Heap baseline {FormatTime(baseline.TimestampUtc)}");
            if (capture.ResolvedModules != capture.RequestedModules || baseline.ResolvedModules != baseline.RequestedModules)
                ImGui.TextDisabled("Plugin deltas need both snapshots to resolve all tracked modules.");
        }
        ImGui.TextWrapped("Object sizes by assembly. Other includes common types like strings and byte arrays.");

        if (!ReferenceEquals(_capture, capture) || !ReferenceEquals(_baseline, baseline))
        {
            _capture = capture;
            _baseline = baseline;
            _rows = Compare(capture, baseline);
        }

        DrawRows(capture, baseline);
        DrawSelection(capture, visibility is null);
    }

    private void DrawRows(ManagedHeapCapture capture, ManagedHeapCapture? baseline)
    {
        using var table = ImRaii.Table("##PluginHeap", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV);
        if (!table)
            return;

        ImGui.TableSetupColumn("Plugin");
        ImGui.TableSetupColumn("Load", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("Objects", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("Object bytes", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableSetupColumn("Since baseline", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableHeadersRow();

        DrawClippedRows(_rows, row =>
        {
            var load = row.Plugin.Load;
            using var id = ImRaii.PushId(load.ContextId);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Selectable(row.Label, _selected == load))
                _selected = load;
            DrawTableCell(row.State);
            DrawTableCell(row.Objects);
            DrawTableCell(row.Bytes);
            DrawTableCell(row.Delta);
        });

        ImGui.TableNextRow();
        DrawTableCell("Other");
        DrawTableCell("—");
        DrawTableCell(capture.OtherObjects.ToString("N0"));
        DrawTableCell(DiagnosticFormatting.FormatBytes(capture.OtherBytes));
        DrawTableCell(baseline is null ? "—" : DiagnosticFormatting.FormatSignedBytes(capture.OtherBytes - baseline.OtherBytes));
    }

    private void DrawSelection(ManagedHeapCapture capture, bool showRoots)
    {
        if (_selected is not { } selected || Array.Find(_rows, row => row.Plugin.Load == selected) is not { } row)
            return;

        ImGui.Spacing();
        ImGui.TextUnformatted(row.Label);
        if (showRoots && row.Present && row.Plugin.Objects > 0)
        {
            ImGui.SameLine();
            using var disabled = ImRaii.Disabled(!diagnostics.CanRunMemoryAction);
            if (ImGui.Button("Find GC roots"))
                diagnostics.ManagedProfiles.StartHeap(selected);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Take a new snapshot and find reference paths to a sample of this load’s objects.");
        }

        if (showRoots && capture.RootTarget == selected)
        {
            foreach (var root in capture.Roots)
                ImGui.TextWrapped($"{root.Kind} → {string.Join(" → ", root.Types)}{(root.Truncated ? " …" : string.Empty)}");
            if (capture.RootSearchTimedOut)
                ImGui.TextDisabled("Root search reached its time limit.");
            else if (capture.Roots.Length == 0)
                ImGui.TextDisabled("No root path found for the sampled objects.");
        }

        if (row.Plugin.Types.Length == 0)
            return;
        using var table = ImRaii.Table("##HeapTypes", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV);
        if (!table)
            return;

        ImGui.TableSetupColumn(row.Present ? "Top types" : "Types at baseline");
        ImGui.TableSetupColumn("Objects", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableSetupColumn("Object bytes", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableHeadersRow();
        foreach (var type in row.Plugin.Types)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextWrapped(type.Name);
            DrawTableCell(type.Objects.ToString("N0"));
            DrawTableCell(DiagnosticFormatting.FormatBytes(type.Bytes));
        }
    }

    private static HeapRow[] Compare(ManagedHeapCapture capture, ManagedHeapCapture? baseline)
    {
        var before = baseline?.Plugins.ToDictionary(plugin => plugin.Load) ?? new Dictionary<HeapLoad, PluginHeap>();
        var complete = baseline is not null && baseline.ResolvedModules == baseline.RequestedModules &&
                       capture.ResolvedModules == capture.RequestedModules;
        var rows = new List<HeapRow>(capture.Plugins.Length + before.Count);
        foreach (var plugin in capture.Plugins)
        {
            before.Remove(plugin.Load, out var previous);
            rows.Add(Describe(plugin, true, complete ? plugin.Bytes - (previous?.Bytes ?? 0) : null));
        }

        foreach (var missing in before.Values)
            rows.Add(Describe(missing, false, complete ? -missing.Bytes : null));
        return rows.ToArray();
    }

    private static HeapRow Describe(PluginHeap plugin, bool present, long? delta)
    {
        var state = !present ? "Absent" : plugin.Retired ? "Retired" : "Loaded";
        return new HeapRow(plugin, present, $"{plugin.Load.Plugin} (gen {plugin.Load.Generation})", state,
            present ? plugin.Objects.ToString("N0") : "—",
            present ? DiagnosticFormatting.FormatBytes(plugin.Bytes) : "—",
            delta is { } bytes ? DiagnosticFormatting.FormatSignedBytes(bytes) : "—");
    }

    private sealed record HeapRow(PluginHeap Plugin, bool Present, string Label, string State, string Objects, string Bytes, string Delta);
}
