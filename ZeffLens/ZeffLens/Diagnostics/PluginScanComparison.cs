using System;
using System.Collections.Generic;
using System.Linq;

namespace ZeffLens.Diagnostics;

internal sealed record PluginScanChange(string Plugin, double? BeforeRate, double? AfterRate)
{
    public double? Change => AfterRate - BeforeRate;
}

internal sealed record PluginScanComparison(ManagedProfile Before, ManagedProfile After, PluginScanChange[] Rows)
{
    public string RateUnit => Before.Mode == ManagedProfileMode.Allocations ? "MiB/s" : "managed ms/s";

    public static string? CaptureIssue(ManagedProfile scan)
    {
        if (!scan.IsScan || !double.IsFinite(scan.Seconds) || scan.Seconds <= 0)
            return "The scan has no usable recording time.";
        if (scan.LostEvents > 0)
            return "The trace dropped events.";
        if (scan.TotalSamples <= 0 || scan.ResolvedPlugins <= 0)
            return "No samples or plugin methods were resolved.";
        return null;
    }

    public static PluginScanComparison? Compare(ManagedProfile before, ManagedProfile after)
    {
        if (ReferenceEquals(before, after) || before.Mode != after.Mode ||
            CaptureIssue(before) is not null || CaptureIssue(after) is not null)
            return null;

        var names = StringComparer.OrdinalIgnoreCase;
        var beforeRows = before.PluginTotals.ToDictionary(row => row.Plugin, names);
        var afterRows = after.PluginTotals.ToDictionary(row => row.Plugin, names);
        var beforeResolved = new HashSet<string>(before.FullyResolvedPlugins ?? [], names);
        var afterResolved = new HashSet<string>(after.FullyResolvedPlugins ?? [], names);
        var rows = afterRows.Keys.Union(beforeRows.Keys, names)
            .Select(plugin => new PluginScanChange(plugin, Endpoint(plugin, before, beforeRows, beforeResolved),
                Endpoint(plugin, after, afterRows, afterResolved)))
            .OrderByDescending(row => row.Change is { } change ? Math.Abs(change) : -1)
            .ThenBy(row => row.Plugin, names).ToArray();
        return new PluginScanComparison(before, after, rows);
    }

    private static double? Endpoint(string plugin, ManagedProfile scan, Dictionary<string, PluginProfileTotal> rows,
        HashSet<string> resolved)
    {
        if (rows.TryGetValue(plugin, out var row))
            return Rate(row, scan);
        return resolved.Contains(plugin) ? 0 : null;
    }

    public static double Rate(PluginProfileTotal row, ManagedProfile scan)
    {
        return (scan.Mode == ManagedProfileMode.Allocations ? row.SampledBytes / (1024d * 1024d) : row.EstimatedManagedMs)
            / scan.Seconds;
    }
}
