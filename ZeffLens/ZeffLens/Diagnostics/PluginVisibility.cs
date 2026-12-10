using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace ZeffLens.Diagnostics;

internal sealed class PluginVisibility(IEnumerable<string> excluded)
{
    private readonly HashSet<string> _excluded = new(excluded, StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<PluginContextSnapshot[], PluginContextSnapshot[]> _contexts = new();
    private readonly ConditionalWeakTable<PluginResourceProbeSnapshot[], PluginResourceProbeSnapshot[]> _resources = new();
    private readonly ConditionalWeakTable<PluginMemoryEvent[], PluginMemoryEvent[]> _events = new();
    private readonly ConditionalWeakTable<ReloadRun[], ReloadRun[]> _runs = new();
    private readonly ConditionalWeakTable<ReloadComparison, ReloadComparison> _comparisons = new();
    private readonly ConditionalWeakTable<ManagedProfile, ManagedProfile> _scans = new();

    private readonly ConditionalWeakTable<ManagedHeapCapture, ManagedHeapCapture> _heaps = new();

    public bool Includes(string? plugin) => plugin is null || !_excluded.Contains(plugin);

    public PluginContextSnapshot[] Contexts(PluginContextSnapshot[] rows)
        => _contexts.GetOrAdd(rows, static (source, filter) => source.Where(row => filter.Includes(row.InternalName)).ToArray(), this);

    public PluginResourceProbeSnapshot[] Resources(PluginResourceProbeSnapshot[] rows)
        => _resources.GetOrAdd(rows, static (source, filter) => source.Where(row => filter.Includes(row.InternalName)).ToArray(), this);

    public PluginMemoryEvent[] Events(PluginMemoryEvent[] rows)
        => _events.GetOrAdd(rows, static (source, filter) => source.Select(filter.FilterEvent).OfType<PluginMemoryEvent>().ToArray(), this);

    public ReloadRun[] Runs(ReloadRun[] rows)
        => _runs.GetOrAdd(rows, static (source, filter) => source.Where(row => filter.Includes(row.Plugin)).ToArray(), this);

    public ReloadComparison? Comparison(ReloadComparison? comparison)
        => comparison is null || !Includes(comparison.Plugin) ? null : _comparisons.GetOrAdd(comparison, static (source, filter) => source with
        {
            Before = filter.FilterCheckpoint(source.Before),
            Unloaded = source.Unloaded is { } unloaded ? filter.FilterCheckpoint(unloaded) : null,
            After = source.After is { } after ? filter.FilterCheckpoint(after) : null,
        }, this);

    public ManagedProfile? Profile(ManagedProfile? profile)
    {
        if (profile is null)
            return null;
        if (!profile.IsScan)
            return Includes(profile.Plugin) ? profile : null;

        return _scans.GetOrAdd(profile, static (source, filter) =>
        {
            var plugins = source.PluginTotals.Where(row => filter.Includes(row.Plugin)).ToArray();
            return source with
            {
                PluginTotals = plugins,
                MatchedSamples = plugins.Sum(row => row.Samples),
                FullyResolvedPlugins = source.FullyResolvedPlugins is { } resolved ? Array.FindAll(resolved, filter.Includes) : null,
            };
        }, this);
    }

    public ManagedHeapCapture? Heap(ManagedHeapCapture? capture)
        => capture is null ? null : _heaps.GetOrAdd(capture, static (source, filter) => source with
        {
            Plugins = source.Plugins.Where(plugin => filter.Includes(plugin.Load.Plugin)).ToArray(),
            RootTarget = null,
            Roots = [],
            RootSearchTimedOut = false,
        }, this);

    public string SampleReason(string reason)
    {
        var separator = reason.LastIndexOf(": ", StringComparison.Ordinal);
        return separator >= 0 && !Includes(reason[(separator + 2)..]) ? reason[..separator] : reason;
    }

    public DiagnosticsReport Report(DiagnosticsReport report) => report with
    {
        Baseline = report.Baseline is { } baseline ? Sample(baseline) : null,
        Snapshots = Array.ConvertAll(report.Snapshots, Sample),
        Events = Events(report.Events),
        PluginContexts = Contexts(report.PluginContexts),
        ResourceProbes = Resources(report.ResourceProbes),
        LastReleaseResult = report.LastReleaseResult is { } release ? release with
        {
            Before = Sample(release.Before),
            After = Sample(release.After),
            FollowUp = release.FollowUp is { } followUp ? Sample(followUp) : null,
        } : null,
        ReloadComparison = Comparison(report.ReloadComparison),
        ReloadRuns = Runs(report.ReloadRuns),
        ManagedProfile = Profile(report.ManagedProfile),
        PluginScan = Profile(report.PluginScan),
        HeapCapture = Heap(report.HeapCapture),
        HeapBaseline = Heap(report.HeapBaseline),
    };

    private MemorySnapshot Sample(MemorySnapshot sample)
    {
        var reason = SampleReason(sample.Reason);
        return reason == sample.Reason ? sample : sample with { Reason = reason };
    }

    private PluginMemoryEvent? FilterEvent(PluginMemoryEvent entry)
    {
        var names = FilterNames(entry.AffectedInternalNames);
        if (names.Length == 0 && entry.AffectedInternalNames.Length > 0)
            return null;

        return entry with
        {
            AffectedInternalNames = names,
            Snapshot = Sample(entry.Snapshot),
            PreviousSnapshot = entry.PreviousSnapshot is { } previous ? Sample(previous) : null,
        };
    }

    private ReloadCheckpoint FilterCheckpoint(ReloadCheckpoint checkpoint)
        => checkpoint with
        {
            Memory = Sample(checkpoint.Memory),
            Heap = Heap(checkpoint.Heap),
            OtherPluginChanges = FilterNames(checkpoint.OtherPluginChanges),
        };

    private string[] FilterNames(string[] names) => Array.FindAll(names, Includes);
}
