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
    private bool _disposed, _inputClosed, _targetControl;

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
    /// </summary>
    internal static (ObsHostProcess Host, ObsHostOutcome Outcome) Start(string hostPath, string runtime, string scratch, TimeSpan deadline,
        bool targetControl = false)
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

        var scope = new ExportProcessScope();
        var process = new Process { StartInfo = info };
        var host = new ObsHostProcess(process, scope) { _targetControl = targetControl };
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
    /// The host's reply ("target-held", "target-refused ...", later "target-revoked ...") arrives in <see cref="Lines"/>.
    /// </summary>
    internal TargetVerdict SendTarget(in ObsGameTarget target, IWindowTargetProbe probe)
    {
        if (!_targetControl) throw new InvalidOperationException("The libobs host was started without target control.");
        TargetVerdict verdict = ObsTargetAdmission.Evaluate(target, probe, (uint)Environment.ProcessId);
        if (verdict == TargetVerdict.Admitted && !Send(target.ToCommand())) verdict = TargetVerdict.ProcessGone;
        return verdict;
    }

    /// <summary>Asks the host to discard its held target. False when the host can no longer be told anything.</summary>
    internal bool ReleaseTarget() => _targetControl && Send(ObsTargetControl.Release);

    private bool Send(string line)
    {
        lock (_input)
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
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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

    private void OnLine(string? line)
    {
        if (line is null) return;
        if (line.Length > MaxLineLength) line = line[..MaxLineLength];
        lock (_lines)
        {
            if (_lines.Count < MaxLines) _lines.Add(line);
        }
        if (line.StartsWith(Prefix + "waiting", StringComparison.Ordinal)) _waiting.TrySetResult();
        else if (line.StartsWith(Prefix + "ready", StringComparison.Ordinal)) _ready.TrySetResult();
    }
}
