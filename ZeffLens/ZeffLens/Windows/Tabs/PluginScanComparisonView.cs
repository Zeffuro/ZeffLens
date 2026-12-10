using System;
using System.Globalization;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using ZeffLens.Diagnostics;
using static ZeffLens.Windows.DiagnosticsWidgets;

namespace ZeffLens.Windows;

internal sealed class PluginScanComparisonView(MemoryDiagnosticsService diagnostics)
{
    private ManagedProfile? _pinned;
    private PluginScanComparison? _comparison;

    public void Clear()
    {
        _pinned = null;
        _comparison = null;
    }

    public void Draw(ManagedProfile latest, PluginVisibility? visibility, ref ManagedProfileMode mode)
    {
        var issue = PluginScanComparison.CaptureIssue(latest);
        using (ImRaii.Disabled(issue is not null || ReferenceEquals(_pinned, latest)))
        {
            if (ImGui.Button(_pinned is null ? "Pin as before" : "Pin latest as before"))
            {
                _pinned = latest;
                _comparison = null;
                mode = latest.Mode;
            }
        }
        if (issue is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(issue);

        if (_pinned is not { } pinned)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Pin a scan, then repeat the same action.");
            return;
        }

        ImGui.SameLine();
        if (ImGui.Button("Clear before"))
        {
            Clear();
            return;
        }

        var before = visibility?.Profile(pinned) ?? pinned;
        var after = visibility?.Profile(latest) ?? latest;
        if (ReferenceEquals(pinned, latest))
        {
            ImGui.TextDisabled("Before pinned. Repeat the same action with another scan in this mode.");
            return;
        }
        if (before.Mode != after.Mode)
        {
            var modeLabel = before.Mode == ManagedProfileMode.Allocations ? "Allocations" : "Managed stacks";
            ImGui.TextDisabled($"Before is pinned in {modeLabel}. Repeat the scan in that mode.");
            return;
        }
        if (issue is not null)
        {
            ImGui.TextDisabled($"Repeat the after scan. {issue}");
            return;
        }

        if (_comparison is not { } comparison || !ReferenceEquals(comparison.Before, before) || !ReferenceEquals(comparison.After, after))
            _comparison = PluginScanComparison.Compare(before, after);
        if (_comparison is not { } current)
            return;

        ImGui.SameLine();
        if (ImGui.Button("Copy comparison"))
            ImGui.SetClipboardText(FormatCopy(current));
        ImGui.SameLine();
        if (ExportButton("Export comparison JSON"))
            _ = ReportExport.WriteAsync(diagnostics, current);

        ImGui.TextUnformatted($"Before ({before.Seconds:0.0}s) and after ({after.Seconds:0.0}s), {current.RateUnit}");
        if (before.Mode == ManagedProfileMode.Stacks && ImGui.IsItemHovered())
            ImGui.SetTooltip("Estimated managed milliseconds per second of recording, summed across threads.");
        if (before.ResolvedAssemblies < before.RequestedAssemblies || after.ResolvedAssemblies < after.RequestedAssemblies)
            ImGui.TextDisabled("Some plugin modules were unresolved. Rates use the samples that could be attributed.");
        if (current.Rows.Length > 0)
            DrawRows(current.Rows);
        else
            ImGui.TextDisabled("No visible plugin matches in either scan.");
    }

    private static void DrawRows(PluginScanChange[] rows)
    {
        using var table = ImRaii.Table("##PluginScanComparison", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV);
        if (!table)
            return;

        ImGui.TableSetupColumn("Plugin");
        ImGui.TableSetupColumn("Before", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("After", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("Change", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableHeadersRow();

        DrawClippedRows(rows, row =>
        {
            ImGui.TableNextRow();
            DrawTableCell(row.Plugin);
            DrawTableCell(row.BeforeRate?.ToString("0.00") ?? "—");
            DrawTableCell(row.AfterRate?.ToString("0.00") ?? "—");
            DrawTableCell(row.Change?.ToString("+0.00;-0.00;0.00") ?? "—");
            if (row.Change is null && ImGui.IsItemHovered())
                ImGui.SetTooltip("One scan has no samples for this plugin and could not confirm its module coverage.");
        });
    }

    private static string FormatCopy(PluginScanComparison comparison)
    {
        var text = new StringBuilder().AppendLine($"Plugin scan comparison ({comparison.RateUnit})");
        AppendEndpoint("Before", comparison.Before);
        AppendEndpoint("After", comparison.After);
        text.AppendLine("Plugin\tBefore\tAfter\tChange");
        foreach (var row in comparison.Rows)
        {
            text.Append(row.Plugin).Append('\t').Append(FormatRate(row.BeforeRate)).Append('\t')
                .Append(FormatRate(row.AfterRate)).Append('\t').AppendLine(FormatRate(row.Change));
        }
        return text.ToString();

        void AppendEndpoint(string label, ManagedProfile scan)
        {
            text.AppendLine(FormattableString.Invariant(
                $"{label} ({scan.Seconds:0.0}s), {scan.MatchedSamples} of {scan.TotalSamples} samples matched, {scan.ResolvedAssemblies} of {scan.RequestedAssemblies} modules resolved"));
        }

        static string FormatRate(double? rate) => rate?.ToString("0.####", CultureInfo.InvariantCulture) ?? "—";
    }
}
