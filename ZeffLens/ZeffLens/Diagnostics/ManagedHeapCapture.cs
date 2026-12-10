using System;

namespace ZeffLens.Diagnostics;

public readonly record struct HeapLoad(string Plugin, int Generation, int ContextId);

public sealed record HeapType(string Name, long Bytes, long Objects);

public sealed record HeapRoot(string Kind, string[] Types, bool Truncated);

public sealed record PluginHeap(HeapLoad Load, bool Retired, long Bytes, long Objects, HeapType[] Types);

public sealed record ManagedHeapCapture(
    DateTime TimestampUtc, double SnapshotMs, double AnalysisMs, long OtherBytes, long OtherObjects,
    int RequestedModules, int ResolvedModules, PluginHeap[] Plugins)
{
    public HeapLoad? RootTarget { get; init; }
    public HeapRoot[] Roots { get; init; } = [];
    public bool RootSearchTimedOut { get; init; }
}

internal sealed record HeapModule(HeapLoad Load, bool Retired, long ModuleId);

internal sealed record HeapCaptureRequest(int ProcessId, string DacPath, HeapModule[] Modules, HeapLoad? RootTarget);
