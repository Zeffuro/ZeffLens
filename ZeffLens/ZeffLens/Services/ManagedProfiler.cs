using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ZeffLens.Diagnostics;

namespace ZeffLens;

internal sealed class ManagedProfiler(
    string helperPath,
    Func<string?, ProfileAssembly[]> getAssemblies,
    Func<int> getPluginRevision,
    Action<Exception> logError,
    Func<HeapModule[]>? getHeapModules = null)
{
    private readonly object _gate = new();
    private volatile CaptureJob? _job;
    private ManagedProfile? _result;
    private ManagedProfile? _scan;
    private ManagedHeapCapture? _heap;
    private ManagedHeapCapture? _heapBaseline;
    private string? _heapError;
    private string? _error;
    private bool _shutDown;
    public bool IsRunning => _job is not null;

    public (ProfileProgress? Progress, bool Cancelling, ManagedProfile? Result, ManagedProfile? Scan, string? Error) Read()
    {
        lock (_gate)
        {
            if (_job is not { } job)
                return (null, false, _result, _scan, _error);

            var secondsLeft = job.Started == 0 ? (double?)null :
                Math.Max(0, job.Seconds - Stopwatch.GetElapsedTime(job.Started).TotalSeconds);
            return (new ProfileProgress(job.Plugin ?? "loaded plugins", secondsLeft, job.Finishing, job.IsHeap),
                job.Cancel.IsCancellationRequested, _result, _scan, _error);
        }
    }

    public (ManagedHeapCapture? Capture, ManagedHeapCapture? Baseline, bool Running, string? Error) ReadHeap()
    {
        lock (_gate)
            return (_heap, _heapBaseline, _job is { IsHeap: true, ReloadHeap: null }, _heapError);
    }

    public void SetHeapBaseline(bool clear = false)
    {
        lock (_gate)
            _heapBaseline = clear ? null : _heap;
    }

    public bool Start(string? plugin, ManagedProfileMode mode, int seconds)
        => Start(plugin, mode, Math.Clamp(seconds, 5, 20), false, null);

    public bool StartHeap(HeapLoad? roots = null)
        => Start(null, default, 0, true, roots);

    internal Task<(ManagedHeapCapture? Capture, string? Error)>? StartReloadHeap(string plugin)
    {
        lock (_gate)
        {
            if (_job is not null || _shutDown)
                return null;

            var completion = new TaskCompletionSource<(ManagedHeapCapture?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var job = new CaptureJob(plugin, 0, true, null) { ReloadHeap = completion };
            _job = job;
            job.Work = Task.Run(() => CaptureAsync(job, default));
            return completion.Task;
        }
    }

    internal void CancelReloadHeap()
    {
        lock (_gate)
        {
            if (_job is { ReloadHeap: not null } job)
                job.Cancel.Cancel();
        }
    }

    private bool Start(string? plugin, ManagedProfileMode mode, int seconds, bool heap, HeapLoad? roots)
    {
        lock (_gate)
        {
            if (_job is not null || _shutDown)
                return false;

            var job = new CaptureJob(plugin, seconds, heap, roots);
            _job = job;
            if (heap)
                _heapError = null;
            else
                _error = null;
            job.Work = Task.Run(() => CaptureAsync(job, mode));
            return true;
        }
    }

    public void Cancel()
    {
        lock (_gate)
            _job?.Cancel.Cancel();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _job?.Cancel.Cancel();
            _result = null;
            _scan = null;
            _heap = null;
            _heapBaseline = null;
            _heapError = null;
            _error = null;
        }
    }

    public Task ShutdownAsync()
    {
        lock (_gate)
        {
            _shutDown = true;
            _job?.Cancel.Cancel();
            return _job?.Work ?? Task.CompletedTask;
        }
    }

    private async Task CaptureAsync(CaptureJob job, ManagedProfileMode mode)
    {
        ManagedProfile? result = null;
        ManagedHeapCapture? heap = null;
        string? error = null;
        try
        {
            job.Cancel.Token.ThrowIfCancellationRequested();
            if (!File.Exists(helperPath))
                throw new ProfileException("Profiler helper is missing. Keep the profiler folder beside ZeffLens.dll.");

            var revision = getPluginRevision();
            if (job.IsHeap)
            {
                var modules = getHeapModules?.Invoke();
                if (job.ReloadHeap is not null)
                    modules = modules?.Where(module => module.Load.Plugin.Equals(job.Plugin, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (modules is not { Length: > 0 })
                    throw new ProfileException("No tracked plugin modules found. Wait for the plugins to load.");

                var heapRequest = new HeapCaptureRequest(Environment.ProcessId,
                    Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "mscordaccore.dll"), modules, job.RootTarget);
                heap = await RunHelperAsync<ManagedHeapCapture>(heapRequest, job).ConfigureAwait(false);
                if (getPluginRevision() != revision)
                    throw new ProfileException("The plugin list changed during the heap capture. Try again.");
                return;
            }

            var assemblies = getAssemblies(job.Plugin);
            if (assemblies.Length == 0)
                throw new ProfileException("No managed assemblies found for this selection. Check that the plugin is loaded.");

            var request = new ProfileRequest(Environment.ProcessId, job.Plugin ?? "Loaded plugins", mode, job.Seconds,
                assemblies.Select(item => item.Identity).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                ReportProgress: true, Targets: assemblies, IsScan: job.Plugin is null);
            result = await RunHelperAsync<ManagedProfile>(request, job).ConfigureAwait(false);
            if (result.IsScan != request.IsScan || result.Mode != request.Mode)
                throw new ProfileException("The profiler helper is out of date. Rebuild or update ZeffLens.");
            if (getPluginRevision() != revision)
                throw new ProfileException("The plugin list changed during profiling. Run it again with the same plugins loaded.");
        }
        catch (ProfileException ex)
        {
            error = ex.Message;
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            error = job.IsHeap ? "Heap capture timed out." : "Profile timed out. Try a shorter run.";
        }
        catch (Exception ex)
        {
            logError(ex);
            error = job.IsHeap ? "Heap capture failed. See the Dalamud log." : "Profile failed. See the Dalamud log.";
        }
        finally
        {
            lock (_gate)
            {
                if (job.ReloadHeap is { } reloadHeap)
                {
                    if (job.Cancel.IsCancellationRequested)
                        reloadHeap.SetCanceled(job.Cancel.Token);
                    else
                        reloadHeap.SetResult((error is null ? heap : null, error));
                }
                else if (!job.Cancel.IsCancellationRequested)
                {
                    if (error is null && result is not null)
                    {
                        if (result.IsScan)
                            _scan = result;
                        else
                            _result = result;
                    }
                    if (job.IsHeap)
                    {
                        if (error is null && heap is not null)
                            _heap = heap;
                        _heapError = error;
                    }
                    else
                    {
                        _error = error;
                    }
                }

                _job = null;
                job.Cancel.Dispose();
            }
        }
    }

    private async Task<T> RunHelperAsync<T>(object request, CaptureJob job) where T : class
    {
        var cancellationToken = job.Cancel.Token;
        var scratch = job.IsHeap ? null : Directory.CreateTempSubdirectory("zefflens-profile-");
        try
        {
            var start = new ProcessStartInfo(helperPath)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(scratch?.FullName ?? "--heap");
            UseHostRuntime(start);

            cancellationToken.ThrowIfCancellationRequested();
            using var helper = Process.Start(start) ?? throw new IOException("Could not start the profiler helper.");
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(55));
                var stdout = ReadHelperOutputAsync<T>(helper.StandardOutput, job, timeout.Token);
                var stderr = helper.StandardError.ReadToEndAsync(timeout.Token);
                await helper.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), timeout.Token).ConfigureAwait(false);
                await helper.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
                await helper.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

                var output = await stdout.ConfigureAwait(false);
                var failure = await stderr.ConfigureAwait(false);
                if (helper.ExitCode != 0)
                {
                    var message = failure.Trim();
                    if (message.Contains("You must install or update .NET", StringComparison.OrdinalIgnoreCase))
                        throw new ProfileException("The profiler helper needs the x64 .NET 10 Runtime.");
                    throw new ProfileException(message.Length == 0 ? "Profiler helper failed." : message[..Math.Min(message.Length, 280)]);
                }

                return output ?? throw new InvalidDataException("Profiler helper returned no results.");
            }
            finally
            {
                await StopHelperAsync(helper).ConfigureAwait(false);
            }
        }
        finally
        {
            try { scratch?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logError(ex); }
        }
    }

    private static void UseHostRuntime(ProcessStartInfo start)
    {
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        if (runtime.Parent is not { Name: "Microsoft.NETCore.App", Parent: { Name: "shared", Parent: { } root } })
            return;

        if (Directory.Exists(Path.Combine(root.FullName, "host", "fxr")))
            start.Environment["DOTNET_ROOT_X64"] = root.FullName;
    }

    private async Task<T?> ReadHelperOutputAsync<T>(StreamReader reader, CaptureJob job, CancellationToken token) where T : class
    {
        T? result = null;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith('{'))
                result = JsonSerializer.Deserialize<T>(line);
            else if (line is "recording" or "finishing")
            {
                lock (_gate)
                {
                    if (line == "recording")
                        job.Started = Stopwatch.GetTimestamp();
                    else
                        job.Finishing = true;
                }
            }
        }

        return result;
    }

    private static async Task StopHelperAsync(Process helper)
    {
        if (helper.HasExited)
            return;

        try { helper.StandardInput.Close(); }
        catch (IOException) { }
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await helper.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!helper.HasExited)
            {
                try { helper.Kill(); }
                catch (InvalidOperationException) when (helper.HasExited) { }
            }
            await helper.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    internal readonly record struct ProfileProgress(string Plugin, double? SecondsLeft, bool Finishing, bool IsHeap);

    private sealed class CaptureJob(string? plugin, int seconds, bool heap, HeapLoad? roots)
    {
        public readonly string? Plugin = plugin;
        public readonly int Seconds = seconds;
        public readonly bool IsHeap = heap;
        public readonly HeapLoad? RootTarget = roots;
        public TaskCompletionSource<(ManagedHeapCapture?, string?)>? ReloadHeap;
        public readonly CancellationTokenSource Cancel = new();
        public Task Work = Task.CompletedTask;
        public long Started;
        public bool Finishing;
    }

    private sealed class ProfileException(string message) : Exception(message);
}
