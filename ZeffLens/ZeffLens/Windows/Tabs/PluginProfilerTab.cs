using System;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ZeffLens.Diagnostics;
using static ZeffLens.Windows.DiagnosticsWidgets;

namespace ZeffLens.Windows;

internal sealed class PluginProfilerTab(MemoryDiagnosticsService diagnostics)
{
    private string? _profilePlugin;
    private string _profileSearch = string.Empty;
    private int _profileSeconds = 10;
    private ManagedProfileMode _profileMode;
    private HotspotDetail _allocationDetail;
    private bool _showStackLeaf;
    private ManagedHotspot[]? _displayedHotspots;
    private HotspotDetail _displayedDetail;
    private string[] _shortMethods = [];
    private string[] _shortDetails = [];
    private string[] _shortLeaves = [];

    private ManagedProfileMode _scanMode;
    private readonly PluginScanComparisonView _scanComparison = new(diagnostics);
    private ManagedProfile? _displayedScan;
    private (PluginProfileTotal Total, string TopMethod)[] _scanRows = [];

    private (string Target, int? Seconds, bool Cancelling, bool Heap, bool Finishing) _lastProgress;
    private string _progressLabel = string.Empty;

    public bool FocusRequested { get; set; }

    public void Draw()
    {
        var (progress, cancelling, result, _, error) = diagnostics.ManagedProfiles.Read();
        if (DrawManagedCaptureProgress(progress, cancelling))
            return;

        DrawLoadedPluginPicker(diagnostics, "Profile target", ref _profilePlugin, ref _profileSearch, includeZeffLens: true);
        var recording = diagnostics.Frames.IsRecording || diagnostics.AddonProfiles.IsRunning;
        var reloading = diagnostics.ReloadInProgress;
        if (DrawCaptureControls(ref _profileMode, "Start profile", recording || reloading || _profilePlugin is null) &&
            _profilePlugin is { } selected)
            diagnostics.ManagedProfiles.Start(selected, _profileMode, _profileSeconds);

        if (reloading)
            ImGui.TextDisabled("Wait for the plugin to reload.");
        else if (recording)
            ImGui.TextDisabled("Another recording is running.");
        else
            ImGui.TextDisabled("Do the slow thing while it records.");

        if (error is not null)
            ImGui.TextColored(WarningColor, error);

        if (result is null)
            return;
        if (diagnostics.GetPluginVisibility()?.Includes(result.Plugin) == false)
        {
            ImGui.TextDisabled("Last profile hidden by the CRP filter.");
            return;
        }

        ImGui.Separator();
        ImGui.TextUnformatted($"{result.Plugin}: {ProfileModeLabel(result.Mode)} ({result.Seconds:0.0}s)");
        ImGui.SameLine();
        if (ExportButton("Export profile JSON"))
            _ = ReportExport.WriteAsync(diagnostics, result);

        ImGui.TextDisabled($"{result.MatchedSamples:N0} of {result.TotalSamples:N0} samples matched");
        if (result.LostEvents > 0)
            ImGui.TextColored(WarningColor, $"Trace incomplete: .NET dropped {result.LostEvents:N0} events.");
        if (result.Hotspots.Length == 0)
        {
            var message = result switch
            {
                { AmbiguousAssemblies: > 0 } => "Multiple loads share an assembly name.",
                { ResolvedMethods: 0 } => "The trace could not resolve the plugin’s methods.",
                { LostEvents: > 0 } => "No usable samples for this plugin.",
                _ => $"No matches for {result.Plugin}. Repeat the action while recording.",
            };
            ImGui.TextWrapped(message);
            return;
        }

        var allocation = result.Mode == ManagedProfileMode.Allocations;
        if (allocation)
            DrawAllocationGrouping(result.AllocationCallers.Length > 0);
        else
            ImGui.Checkbox("Break down by stack leaf", ref _showStackLeaf);

        var detail = allocation ? _allocationDetail : _showStackLeaf ? HotspotDetail.StackLeaf : HotspotDetail.Method;
        if (detail == HotspotDetail.Method && result.Methods.Length == 0)
            detail = allocation ? HotspotDetail.AllocatedType : HotspotDetail.StackLeaf;

        var rows = detail switch
        {
            HotspotDetail.Method => result.Methods,
            HotspotDetail.Caller => result.AllocationCallers,
            _ => result.Hotspots,
        };

        ImGui.SameLine();
        if (ImGui.Button("Copy hotspots"))
            CopyManagedHotspots(result, rows, detail);

        ImGui.TextDisabled(allocation
            ? "Estimated allocations during the run. Right-click to copy."
            : "Estimated managed time across threads. Right-click to copy.");

        DrawManagedHotspots(result, rows, detail);
    }

    private void DrawAllocationGrouping(bool hasCallers)
    {
        if (!hasCallers && _allocationDetail == HotspotDetail.Caller)
            _allocationDetail = HotspotDetail.Method;

        ImGui.SetNextItemWidth(150);
        using var combo = ImRaii.Combo("Group by", DetailLabel(_allocationDetail));
        if (ImGui.IsItemHovered())
        {
            if (_allocationDetail == HotspotDetail.Caller)
                ImGui.SetTooltip("Nearest resolved caller outside the allocating type.");
            else if (_allocationDetail == HotspotDetail.AllocatedType)
                ImGui.SetTooltip("Sampled object type and deepest stack frame.");
        }
        if (!combo)
            return;

        if (ImGui.Selectable("Method", _allocationDetail == HotspotDetail.Method))
            _allocationDetail = HotspotDetail.Method;
        if (ImGui.Selectable("Allocated type", _allocationDetail == HotspotDetail.AllocatedType))
            _allocationDetail = HotspotDetail.AllocatedType;
        if (hasCallers && ImGui.Selectable("Caller", _allocationDetail == HotspotDetail.Caller))
            _allocationDetail = HotspotDetail.Caller;
    }

    private bool DrawManagedCaptureProgress(ManagedProfiler.ProfileProgress? progress, bool cancelling)
    {
        if (progress is not { } active)
            return false;

        var target = diagnostics.GetPluginVisibility()?.Includes(active.Plugin) == false ? "hidden plugin" : active.Plugin;
        int? seconds = active.SecondsLeft is { } remaining ? (int)Math.Ceiling(remaining) : null;
        var state = (target, seconds, cancelling, active.IsHeap, active.Finishing);
        if (_lastProgress != state)
        {
            _lastProgress = state;
            _progressLabel = state switch
            {
                (_, _, true, _, _) => "Cancelling…",
                (_, _, _, true, _) => "Capturing heap…",
                (_, _, _, _, true) => "Reading trace…",
                (_, { } time, _, _, _) => $"Recording {target} ({time}s left)",
                _ => $"Starting {target}…",
            };
        }
        ImGui.TextUnformatted(_progressLabel);
        ImGui.SameLine();
        using (ImRaii.Disabled(cancelling))
        {
            if (ImGui.Button("Cancel"))
                diagnostics.ManagedProfiles.Cancel();
        }
        return true;
    }

    private void DrawManagedHotspots(ManagedProfile result, ManagedHotspot[] rows, HotspotDetail detail)
    {
        var allocation = result.Mode == ManagedProfileMode.Allocations;
        var detailed = detail != HotspotDetail.Method;
        var showAllocationLeaf = detail == HotspotDetail.AllocatedType;
        if (!ReferenceEquals(rows, _displayedHotspots) || _displayedDetail != detail)
        {
            _displayedHotspots = rows;
            _displayedDetail = detail;
            _shortMethods = Array.ConvertAll(rows, row => ShortMethod(row.Method));
            _shortDetails = detailed ? Array.ConvertAll(rows, row => DetailValue(row, detail) is { } value
                ? detail == HotspotDetail.AllocatedType ? value : ShortMethod(value)
                : "—") : [];
            _shortLeaves = showAllocationLeaf ? Array.ConvertAll(rows, row => row.Leaf is { } leaf ? ShortMethod(leaf) : "—") : [];
        }

        using var table = ImRaii.Table("##ManagedHotspots", 3 + (detailed ? 1 : 0) + (showAllocationLeaf || !allocation ? 1 : 0),
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV);
        if (!table)
            return;

        ImGui.TableSetupColumn("Plugin method", ImGuiTableColumnFlags.WidthStretch, 2);
        var detailLabel = DetailLabel(detail);
        var copyDetailLabel = $"Copy {detailLabel.ToLowerInvariant()}";
        if (detailed)
            ImGui.TableSetupColumn(detailLabel);
        if (showAllocationLeaf)
            ImGui.TableSetupColumn("Stack leaf");
        ImGui.TableSetupColumn("Samples", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableSetupColumn(allocation ? "Est. bytes" : "Est. ms", ImGuiTableColumnFlags.WidthFixed, 100);
        if (!allocation)
            ImGui.TableSetupColumn("Est. self ms", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableHeadersRow();

        for (var i = 0; i < rows.Length; i++)
        {
            var hotspot = rows[i];
            using var id = ImRaii.PushId(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawProfileCell(_shortMethods[i], hotspot.Method, "Copy method", hotspot, allocation, detail);
            if (detailed)
            {
                ImGui.TableNextColumn();
                DrawProfileCell(_shortDetails[i], DetailValue(hotspot, detail), copyDetailLabel, hotspot, allocation, detail);
            }
            if (showAllocationLeaf)
            {
                ImGui.TableNextColumn();
                DrawProfileCell(_shortLeaves[i], hotspot.Leaf, "Copy stack leaf", hotspot, allocation, detail,
                    hotspot.Leaf is null ? "The leaf is the plugin method or was unavailable." : null);
            }
            DrawTableCell(hotspot.Samples.ToString("N0"));
            DrawTableCell(allocation ? DiagnosticFormatting.FormatBytes(hotspot.SampledBytes) :
                FormatProfileTime(hotspot.EstimatedManagedMs));
            if (!allocation)
                DrawTableCell(FormatProfileTime(hotspot.EstimatedSelfMs));
        }
    }

    private static void DrawProfileCell(string label, string? fullName, string copyLabel, ManagedHotspot row, bool allocation,
        HotspotDetail detail, string? missingTooltip = null)
    {
        ImGui.TextWrapped(label);
        if ((fullName ?? missingTooltip) is { } tooltip && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        using var popup = ImRaii.ContextPopupItem(copyLabel);
        if (!popup)
            return;

        if (fullName is not null && ImGui.MenuItem(copyLabel))
            ImGui.SetClipboardText(fullName);
        if (ImGui.MenuItem("Copy row"))
            ImGui.SetClipboardText(FormatHotspotRow(row, allocation, detail));
    }

    private static void CopyManagedHotspots(ManagedProfile result, ManagedHotspot[] rows, HotspotDetail detail)
    {
        var allocation = result.Mode == ManagedProfileMode.Allocations;
        var text = new StringBuilder().AppendLine($"{result.Plugin} ({ProfileModeLabel(result.Mode)}, {result.Seconds:0.0}s)")
            .AppendLine($"{result.MatchedSamples:N0} of {result.TotalSamples:N0} samples matched, {result.LostEvents:N0} events lost")
            .Append("Module\tPlugin method");
        if (detail != HotspotDetail.Method)
            text.Append('\t').Append(DetailLabel(detail));
        if (detail == HotspotDetail.AllocatedType)
            text.Append("\tStack leaf");
        text.AppendLine(allocation ? "\tSamples\tEstimated bytes" : "\tSamples\tEstimated ms\tEstimated self ms");
        foreach (var row in rows)
            text.AppendLine(FormatHotspotRow(row, allocation, detail));
        ImGui.SetClipboardText(text.ToString());
    }

    private static string FormatHotspotRow(ManagedHotspot row, bool allocation, HotspotDetail detail)
    {
        var cell = detail == HotspotDetail.Method ? string.Empty : $"\t{DetailValue(row, detail)}";
        if (detail == HotspotDetail.AllocatedType)
            cell += $"\t{row.Leaf}";
        return allocation
            ? FormattableString.Invariant($"{row.Module}\t{row.Method}{cell}\t{row.Samples}\t{row.SampledBytes}")
            : FormattableString.Invariant($"{row.Module}\t{row.Method}{cell}\t{row.Samples}\t{row.EstimatedManagedMs:0.00}\t{row.EstimatedSelfMs:0.00}");
    }

    private static string DetailLabel(HotspotDetail detail) => detail switch
    {
        HotspotDetail.AllocatedType => "Allocated type",
        HotspotDetail.Caller => "Caller",
        HotspotDetail.StackLeaf => "Stack leaf",
        _ => "Method",
    };

    private static string? DetailValue(ManagedHotspot row, HotspotDetail detail) => detail switch
    {
        HotspotDetail.AllocatedType => row.AllocationType,
        HotspotDetail.Caller => row.Caller,
        HotspotDetail.StackLeaf => row.Leaf,
        _ => null,
    };

    private enum HotspotDetail
    {
        Method,
        AllocatedType,
        Caller,
        StackLeaf,
    }

    private static string ShortMethod(string method)
    {
        var parameters = method.IndexOf('(');
        var end = parameters < 0 ? method.Length : parameters;
        var member = method.AsSpan(0, end);
        var memberSeparator = member.LastIndexOf('.');
        if (memberSeparator > 0)
            member = member[(member[..memberSeparator].LastIndexOf('.') + 1)..];
        var suffix = parameters < 0 ? string.Empty : method.AsSpan(parameters).SequenceEqual("()") ? "()" : "(…)";
        return string.Concat(member, suffix);
    }

    private static string FormatProfileTime(double ms) => ms > 0 ? $"{ms:0.0}" : "—";
    private static string ProfileModeLabel(ManagedProfileMode mode) => mode == ManagedProfileMode.Stacks ? "Managed stacks" : "Allocations";

    private static void DrawProfileMode(ref ManagedProfileMode mode)
    {
        ImGui.SetNextItemWidth(145);
        using var combo = ImRaii.Combo("Mode", ProfileModeLabel(mode));
        if (!combo)
            return;

        if (ImGui.Selectable("Managed stacks", mode == ManagedProfileMode.Stacks))
            mode = ManagedProfileMode.Stacks;
        if (ImGui.Selectable("Allocations", mode == ManagedProfileMode.Allocations))
            mode = ManagedProfileMode.Allocations;
    }

    public void DrawScan()
    {
        var (progress, cancelling, _, scan, error) = diagnostics.ManagedProfiles.Read();
        if (DrawManagedCaptureProgress(progress, cancelling))
            return;

        var busy = diagnostics.Frames.IsRecording || diagnostics.AddonProfiles.IsRunning || diagnostics.ReloadInProgress;
        if (DrawCaptureControls(ref _scanMode, "Scan plugins", busy))
            diagnostics.ManagedProfiles.Start(null, _scanMode, _profileSeconds);

        if (ImGui.Button("Dalamud timings"))
            Service.CommandManager.ProcessCommand("/xlstats");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Framework and ImGui callbacks. Sort by Longest for spikes or Average for steady work.");

        if (error is not null)
            ImGui.TextColored(WarningColor, error);
        if (scan is null)
        {
            _scanComparison.Clear();
            return;
        }

        ImGui.Separator();
        var visibility = diagnostics.GetPluginVisibility();
        _scanComparison.Draw(scan, visibility, ref _scanMode);
        ImGui.Separator();
        scan = visibility?.Profile(scan) ?? scan;
        var coverage = visibility is null
            ? $", {scan.ResolvedPlugins:N0} of {scan.RequestedPlugins:N0} plugins resolved"
            : string.Empty;
        ImGui.TextUnformatted($"{ProfileModeLabel(scan.Mode)} ({scan.Seconds:0.0}s){coverage}");
        ImGui.SameLine();
        if (ExportButton("Export scan JSON"))
            _ = ReportExport.WriteAsync(diagnostics, scan);
        ImGui.SameLine();
        if (ImGui.Button("Copy scan"))
            ImGui.SetClipboardText(FormatScan(scan));

        if (scan.LostEvents > 0)
            ImGui.TextColored(WarningColor, $"Trace incomplete: .NET dropped {scan.LostEvents:N0} events.");
        if (scan.PluginTotals.Length == 0)
        {
            ImGui.TextWrapped("No plugin stacks matched. Repeat the action while recording.");
            return;
        }

        if (scan.Mode == ManagedProfileMode.Allocations)
            ImGui.TextDisabled("Allocation estimates can include work called by the plugin.");

        DrawPluginScanTable(scan);
    }

    private bool DrawCaptureControls(ref ManagedProfileMode mode, string button, bool busy)
    {
        DrawProfileMode(ref mode);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("Seconds", ref _profileSeconds, 5))
            _profileSeconds = Math.Clamp(_profileSeconds, 5, 20);

        ImGui.SameLine();
        using var disabled = ImRaii.Disabled(busy);
        return ImGui.Button(button);
    }

    private static string FormatScan(ManagedProfile scan)
    {
        var allocation = scan.Mode == ManagedProfileMode.Allocations;
        var text = new StringBuilder()
            .AppendLine($"{ProfileModeLabel(scan.Mode)} ({scan.Seconds:0.0}s)")
            .AppendLine($"{scan.MatchedSamples:N0} of {scan.TotalSamples:N0} samples matched, {scan.LostEvents:N0} events lost")
            .AppendLine(allocation ? "Plugin\tEstimated bytes\tMiB/s\tSamples\tTop method" : "Plugin\tEstimated managed ms\tManaged hits\tTop method");

        foreach (var row in scan.PluginTotals)
        {
            text.AppendLine(allocation
                ? FormattableString.Invariant($"{row.Plugin}\t{row.SampledBytes}\t{AllocationRate(row, scan):0.##}\t{row.Samples}\t{row.TopMethod}")
                : FormattableString.Invariant($"{row.Plugin}\t{row.EstimatedManagedMs:0.00}\t{row.ManagedSamples}\t{row.TopMethod}"));
        }
        return text.ToString();
    }

    private static double AllocationRate(PluginProfileTotal row, ManagedProfile scan)
        => scan.Seconds > 0 ? PluginScanComparison.Rate(row, scan) : 0;

    private void DrawPluginScanTable(ManagedProfile scan)
    {
        if (!ReferenceEquals(scan, _displayedScan))
        {
            _displayedScan = scan;
            _scanRows = Array.ConvertAll(scan.PluginTotals, row => (row, ShortMethod(row.TopMethod)));
        }

        var allocation = scan.Mode == ManagedProfileMode.Allocations;
        using var table = ImRaii.Table("##RankedPlugins", allocation ? 5 : 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV);
        if (!table)
            return;

        ImGui.TableSetupColumn("Plugin");
        ImGui.TableSetupColumn(allocation ? "Est. allocated" : "Est. managed ms", ImGuiTableColumnFlags.WidthFixed, 125);
        if (allocation)
            ImGui.TableSetupColumn("Est. MiB/s", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableSetupColumn(allocation ? "Samples" : "Managed hits", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableSetupColumn("Top method");
        ImGui.TableHeadersRow();

        DrawClippedRows(_scanRows, display =>
        {
            var (row, topMethod) = display;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Selectable(row.Plugin))
            {
                _profilePlugin = row.Plugin;
                _profileMode = scan.Mode;
                FocusRequested = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Open plugin profile");
            if (allocation)
            {
                DrawTableCell(DiagnosticFormatting.FormatBytes(row.SampledBytes));
                DrawTableCell(scan.Seconds > 0 ? $"{AllocationRate(row, scan):0.##}" : "—");
                DrawTableCell(row.Samples.ToString("N0"));
            }
            else
            {
                DrawTableCell(FormatProfileTime(row.EstimatedManagedMs));
                DrawTableCell(row.ManagedSamples.ToString("N0"));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{row.Samples:N0} total stack matches including external frames");
            }
            DrawTableCell(topMethod);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(row.TopMethod);
        });
    }
}
