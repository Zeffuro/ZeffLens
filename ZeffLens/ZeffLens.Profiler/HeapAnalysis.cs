using System.Diagnostics;
using Microsoft.Diagnostics.Runtime;
using ZeffLens.Diagnostics;

namespace ZeffLens.Profiler;

internal static class HeapAnalysis
{
    internal static ManagedHeapCapture Read(HeapCaptureRequest request, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        using var target = DataTarget.CreateSnapshotAndAttach(request.ProcessId, new DataTargetOptions { SymbolPaths = [] });
        var snapshotMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var captured = DateTime.UtcNow;
        started = Stopwatch.GetTimestamp();

        stop.ThrowIfCancellationRequested();
        using var runtime = target.ClrVersions.Single().CreateRuntime(request.DacPath);
        var heap = runtime.Heap;
        if (!heap.CanWalkHeap)
            throw new InvalidOperationException("The snapshot caught the runtime in a GC. Try again.");

        var requested = request.Modules.GroupBy(module => module.ModuleId)
            .Where(group => group.Select(module => module.Load).Distinct().Count() == 1)
            .ToDictionary(group => (ulong)group.Key, group => group.First());
        var resolved = runtime.EnumerateModules().Select(module => module.Address).ToHashSet();
        resolved.IntersectWith(requested.Keys);

        var groups = resolved.Select(id => requested[id]).DistinctBy(module => module.Load)
            .ToDictionary(module => module.Load, module => new LoadTotals(module.Retired));
        if (groups.Count == 0)
            throw new InvalidOperationException("The snapshot did not resolve any tracked plugin modules.");

        long otherBytes = 0, otherObjects = 0;
        var rootCandidates = new PriorityQueue<ulong, ulong>();
        foreach (var obj in heap.EnumerateObjects())
        {
            stop.ThrowIfCancellationRequested();
            if (obj.Type is not { IsFree: false } type)
                continue;

            var size = obj.Size;
            if (!resolved.Contains(type.Module.Address) || !requested.TryGetValue(type.Module.Address, out var owner))
            {
                otherBytes += (long)size;
                otherObjects++;
                continue;
            }

            var totals = groups[owner.Load];
            totals.Add(type, (long)size);
            if (owner.Load == request.RootTarget)
            {
                if (rootCandidates.Count < 8)
                    rootCandidates.Enqueue(obj.Address, size);
                else
                    rootCandidates.EnqueueDequeue(obj.Address, size);
            }
        }

        var roots = new List<HeapRoot>();
        var timedOut = false;
        if (rootCandidates.Count > 0)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                var finder = new GCRoot(heap, rootCandidates.UnorderedItems.Select(entry => entry.Element));
                foreach (var (root, path) in finder.EnumerateRootPaths(timeout.Token).Take(4))
                {
                    var types = new List<string>();
                    GCRoot.ChainLink? link = path;
                    for (; link is not null && types.Count < 20; link = link.Next)
                        types.Add(heap.GetObject(link.Object).Type?.Name ?? "Unknown type");
                    roots.Add(new HeapRoot(root.RootKind.ToString(), types.ToArray(), link is not null));
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                timedOut = true;
            }
        }

        return new ManagedHeapCapture(captured, snapshotMs, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            otherBytes, otherObjects, request.Modules.Length, resolved.Count,
            groups.Select(pair => pair.Value.ToPlugin(pair.Key)).OrderByDescending(plugin => plugin.Bytes).ToArray())
        {
            RootTarget = request.RootTarget,
            Roots = roots.ToArray(),
            RootSearchTimedOut = timedOut,
        };
    }

    private sealed class LoadTotals(bool retired)
    {
        private readonly Dictionary<ClrType, (long Bytes, long Objects)> _types = new(ReferenceEqualityComparer.Instance);
        private long _bytes;
        private long _objects;

        public void Add(ClrType type, long bytes)
        {
            _bytes += bytes;
            _objects++;
            var totals = _types.GetValueOrDefault(type);
            _types[type] = (totals.Bytes + bytes, totals.Objects + 1);
        }

        public PluginHeap ToPlugin(HeapLoad load)
            => new(load, retired, _bytes, _objects, _types.OrderByDescending(row => row.Value.Bytes).Take(12)
                .Select(row => new HeapType(row.Key.Name ?? "Unknown type", row.Value.Bytes, row.Value.Objects)).ToArray());
    }
}
