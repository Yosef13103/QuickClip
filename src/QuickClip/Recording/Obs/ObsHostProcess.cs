using System.Diagnostics;
using System.Text;
using QuickClip.Media;

namespace QuickClip.Recording.Obs;

internal enum ObsHostOutcome { Ready, Exited, TimedOut }

/// <summary>
/// Owns one QuickClip.ObsHost process: libobs never loads into QuickClip, and the host cannot outlive its owner.
/// The host is started in a fresh empty working directory, joined to a kill-on-close job before it is told to
/// start, given a bounded start-up deadline and a bounded cooperative stop, then killed.
/// Not wired into recording yet: this is the isolated lifecycle proof for the libobs capture path.
/// </summary>
internal sealed class ObsHostProcess : IDisposable
{
    internal const string Prefix = "qc-obs-host: ";
    private const int MaxLines = 200, MaxLineLength = 400;

    private readonly Process _process;
    private readonly ExportProcessScope _scope;
    private readonly List<string> _lines = [];
    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _input = new();
    private bool _disposed, _inputClosed;
    private ObsTargetOwner? _owner;

    private ObsHostProcess(Process process, ExportProcessScope scope)
    {
        _process = process;
        _scope = scope;
    }

    internal int ProcessId => _process.Id;
    internal bool HasExited => _process.HasExited;
    internal int? ExitCode => _process.HasExited ? _process.ExitCode : null;

    /// <summary>Bounded copy of the host's protocol and warning lines.</summary>
    internal IReadOnlyList<string> Lines { get { lock (_lines) return [.. _lines]; } }

    /// <summary>
    /// Starts the host and waits until it reports libobs ready, it exits, or <paramref name="deadline"/> passes
    /// (the host is then killed). <paramref name="scratch"/> must not exist yet; it becomes the host's working directory.
    /// <paramref name="stockModule"/> asks for one stock module (see <see cref="ObsStockModuleGate"/>); null loads none.
    /// </summary>
    internal static (ObsHostProcess Host, ObsHostOutcome Outcome) Start(string hostPath, string runtime, string scratch, TimeSpan deadline,
        bool targetControl = false, string? stockModule = null)
    {
        if (!Path.IsPathFullyQualified(hostPath) || !Path.IsPathFullyQualified(runtime) || !Path.IsPathFullyQualified(scratch))
            throw new ArgumentException("The libobs host, runtime and scratch paths must be absolute.");
        if (Path.Exists(scratch)) throw new IOException("The libobs host working directory must be new.");
        Directory.CreateDirectory(scratch);

        var info = new ProcessStartInfo(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = scratch,
        };
        info.ArgumentList.Add("--runtime");
        info.ArgumentList.Add(runtime);
        info.ArgumentList.Add("--scratch");
        info.ArgumentList.Add(scratch);
        info.ArgumentList.Add("--start-timeout-ms");
        info.ArgumentList.Add(((int)Math.Clamp(deadline.TotalMilliseconds, 1, 600_000)).ToString());
        info.ArgumentList.Add("--target-control");
        info.ArgumentList.Add(targetControl ? "on" : "off");
        // Opt-in only; the host verifies the module's pins and refuses it unless ObsStockModuleGate permits it.
        if (stockModule is not null)
        {
            info.ArgumentList.Add("--stock-module");
            info.ArgumentList.Add(stockModule);
        }

        var scope = new ExportProcessScope();
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var host = new ObsHostProcess(process, scope) { _owner = targetControl ? new ObsTargetOwner(ObsTargetLoop.MonotonicMs) : null };
        process.Exited += (_, _) => host._owner?.Close("exit");
        process.OutputDataReceived += (_, e) => host.OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => host.OnLine(e.Data is null ? null : "stderr " + e.Data);
        try
        {
            process.Start();
            // The host verifies its payload and then waits for "start": nothing from libobs is loaded before it
            // belongs to the job.
            scope.Attach(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            host.Dispose();
            throw;
        }

        var timer = Stopwatch.StartNew();
        Task exited = process.WaitForExitAsync();
        if (Task.WaitAny([host._waiting.Task, exited], deadline) != 0)
            return (host, host.Finish(exited));
        // False only when the host exited between "waiting" and "start"; its exit code reports why.
        host.Send("start");
        TimeSpan left = deadline - timer.Elapsed;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        if (Task.WaitAny([host._ready.Task, exited], left) != 0)
            return (host, host.Finish(exited));
        return (host, ObsHostOutcome.Ready);
    }

    /// <summary>Asks the host to shut libobs down, waits <paramref name="cooperative"/>, then kills it. True when it stopped by itself.</summary>
    internal bool Stop(TimeSpan cooperative)
    {
        _owner?.Close("stop");
        lock (_input)
        {
            if (!_inputClosed && !_process.HasExited)
            {
                try
                {
                    _process.StandardInput.WriteLine("stop");
                    _process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // Already gone.
                }
            }
            _inputClosed = true;
        }
        if (_process.WaitForExit(cooperative))
        {
            _process.WaitForExit(); // Drains the redirected output.
            return true;
        }
        Kill();
        return false;
    }

    /// <summary>
    /// Opt-in: names one exact game window to a host started with target control. The owner admits it first in its
    /// own process (the host admits it again and keeps re-checking it); a refused target is never sent. The owner's
    /// eligibility decision stays the authority: this only carries a window it already chose, and never resolves one.
    /// Returns "pending" when the request was sent: that is local admission only, not host acceptance, which is
    /// <see cref="TargetState"/> <see cref="OwnerTargetState.Held"/> after the host's correlated reply (see
    /// <see cref="WaitTarget"/>). Otherwise the refusal reason ("busy", "closed", "discarded", a verdict, "exit").
    /// </summary>
    internal string SendTarget(in ObsGameTarget target, IWindowTargetProbe probe)
    {
        if (_owner is null) throw new InvalidOperationException("The libobs host was started without target control.");
        lock (_input)
        {
            // Requested and written under one lock, so sequence numbers reach the host in order.
            string? command = _owner.Request(target, probe, (uint)Environment.ProcessId, out string reason);
            if (command is null) return reason;
            if (SendLocked(command)) return reason;
            _owner.Close("exit");
            return "exit";
        }
    }

    /// <summary>Asks the host to discard the target it acknowledged. False when nothing is held or the host can't be told.</summary>
    internal bool ReleaseTarget()
    {
        if (_owner is null) return false;
        lock (_input)
        {
            if (_inputClosed || _process.HasExited) return false;
            if (_owner.Release() is not string command) return false;
            if (SendLocked(command)) return true;
            _owner.Close("exit");
            return false;
        }
    }

    /// <summary>Where the owner's request stands; only <see cref="OwnerTargetState.Held"/> means the host accepted it.</summary>
    internal OwnerTargetState TargetState => _owner?.State ?? OwnerTargetState.Closed;

    /// <summary>Waits for the host's reply to a request or release; an overdue or protocol-violating reply kills the host.</summary>
    internal OwnerTargetState WaitTarget(TimeSpan wait)
    {
        if (_owner is null) return OwnerTargetState.Closed;
        OwnerTargetState state = _owner.WaitSettled(wait);
        if (state == OwnerTargetState.Faulted) KillNow();
        return state;
    }

    private bool Send(string line)
    {
        lock (_input) return SendLocked(line);
    }

    private bool SendLocked(string line)
    {
        if (_inputClosed || _process.HasExited) return false;
        try
        {
            _process.StandardInput.WriteLine(line);
            _process.StandardInput.Flush();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _owner?.Close("disposed");
        Kill();
        _scope.Dispose();
        _process.Dispose();
    }

    private ObsHostOutcome Finish(Task exited)
    {
        if (exited.IsCompleted)
        {
            _process.WaitForExit();
            return ObsHostOutcome.Exited;
        }
        Kill();
        return ObsHostOutcome.TimedOut;
    }

    private void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // Never started or already reaped.
        }
    }

    /// <summary>Kills without waiting: safe from the output callback, where waiting for exit would block the drain.</summary>
    private void KillNow()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Never started or already reaped.
        }
    }

    private void OnLine(string? line)
    {
        if (line is null)
        {
            _owner?.Close("exit");
            return;
        }
        if (line.Length > MaxLineLength) line = line[..MaxLineLength];
        lock (_lines)
        {
            if (_lines.Count < MaxLines) _lines.Add(line);
        }
        if (_owner is not null && line.StartsWith(Prefix + "target-", StringComparison.Ordinal))
        {
            if (!_owner.OnReply(line[Prefix.Length..])) KillNow(); // A protocol violation ends the host.
        }
        else if (line.StartsWith(Prefix + "waiting", StringComparison.Ordinal)) _waiting.TrySetResult();
        else if (line.StartsWith(Prefix + "ready", StringComparison.Ordinal)) _ready.TrySetResult();
    }
}
