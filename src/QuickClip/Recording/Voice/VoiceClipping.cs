namespace QuickClip.Recording.Voice;

/// <summary>
/// A copy of the microphone stem the running recording already captures. It opens no device: when the recording has
/// no selected microphone there is nothing to open.
/// </summary>
internal interface IVoiceMicSource
{
    /// <summary>Whether the running recording captures a selected microphone.</summary>
    bool Available();
    /// <summary>Starts an empty copy for one reader; 0 when there is nothing to copy. An earlier token stops working.</summary>
    long Open();
    /// <summary>48 kHz mono samples moved into <paramref name="buffer"/>; 0 when none are ready, -1 once the token no longer works.</summary>
    int Read(long token, float[] buffer, out long dropped);
    /// <summary>Stops and frees the copy, if <paramref name="token"/> is still the current one.</summary>
    void Close(long token);
}

/// <summary>The native recording's selected microphone stem (see <c>VoiceTap.h</c>).</summary>
internal sealed class NativeVoiceMicSource : IVoiceMicSource
{
    public bool Available() => CaptureEngine.VoiceTapAvailable();
    public long Open() => CaptureEngine.OpenVoiceTap();
    public int Read(long token, float[] buffer, out long dropped) => CaptureEngine.ReadVoiceTap(token, buffer, out dropped);
    public void Close(long token) => CaptureEngine.CloseVoiceTap(token);
}

/// <summary>
/// Connects the voice clip listener to a recording's selected microphone stem and turns a heard phrase into a clip save.
/// Nothing is connected unless the user opted in and the recording captures a microphone; the microphone is authorized
/// for the listener only while connected. Disconnecting (stop, opt-out, source switch, a tap that stops working, dispose)
/// revokes the authorization, closes and frees the tap and makes queued samples and pending triggers stale: a phrase
/// heard under an earlier connection never saves. Recording or testing a phrase never saves (the listener only triggers
/// while idle), and the listener's cooldown and the recorder's own save gates still apply.
/// </summary>
internal sealed class VoiceClipping : IDisposable
{
    /// <summary>Samples taken from the tap per read: 200 ms at 48 kHz.</summary>
    internal const int ReadSamples = 9600;
    static readonly TimeSpan ReadInterval = TimeSpan.FromMilliseconds(50);
    static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(200);
    static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(2);

    readonly VoiceTrigger _trigger;
    readonly IVoiceMicSource _source;
    readonly Func<Task> _save;
    readonly Action<string>? _diagnostic;
    readonly bool _ownsTrigger;
    readonly object _gate = new();
    readonly List<Thread> _pumps = [];

    bool _optedIn, _connected, _disposed;
    int _connection;                                    // bumps on every connect and disconnect
    int _authorization;                                 // the listener's authorization for the current connection, 0 when none
    long _token;                                        // the current connection's open tap, 0 when none
    ManualResetEventSlim? _stop;

    long _saves, _suppressed, _tapDropped, _samplesFed;
    /// <summary>Saves requested, triggers refused as stale, samples the tap lost and samples handed to the listener.</summary>
    public long Saves => Interlocked.Read(ref _saves);
    public long Suppressed => Interlocked.Read(ref _suppressed);
    public long TapDropped => Interlocked.Read(ref _tapDropped);
    public long SamplesFed => Interlocked.Read(ref _samplesFed);

    public VoiceClipping(VoiceTrigger trigger, IVoiceMicSource source, Func<Task> save, Action<string>? diagnostic = null,
        bool ownsTrigger = false)
    {
        _trigger = trigger;
        _source = source;
        _save = save;
        _diagnostic = diagnostic;
        _ownsTrigger = ownsTrigger;
        _trigger.TriggeredInAuthorization += OnTriggered;
    }

    public VoiceTrigger Trigger => _trigger;

    public bool Connected
    {
        get
        {
            lock (_gate)
                return _connected;
        }
    }

    /// <summary>The tap the current connection holds open, 0 when none (closed while nothing is listening).</summary>
    internal long Token
    {
        get
        {
            lock (_gate)
                return _token;
        }
    }

    /// <summary>The listener's authorization a trigger must carry to save, 0 while disconnected.</summary>
    internal int Authorization
    {
        get
        {
            lock (_gate)
                return _authorization;
        }
    }

    internal int LivePumps
    {
        get
        {
            lock (_gate)
            {
                _pumps.RemoveAll(t => !t.IsAlive);
                return _pumps.Count;
            }
        }
    }

    /// <summary>The user's explicit choice; opting out disconnects at once.</summary>
    public void OptIn(bool optedIn)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _optedIn = optedIn;
        }
        if (!optedIn) Disconnect();
    }

    public void Configure(bool enabled, VoiceSensitivity sensitivity) => _trigger.Configure(enabled, sensitivity);

    /// <summary>
    /// Connects to the running recording's microphone stem, replacing any earlier connection. Refused without the
    /// opt-in or a selected microphone.
    /// </summary>
    public bool Connect()
    {
        Disconnect();
        if (!_source.Available()) return false;
        lock (_gate)
        {
            if (_disposed || !_optedIn || _connected) return false;
            int connection = ++_connection;
            _connected = true;
            _authorization = _trigger.SetMicAuthorized(true);
            if (_authorization == 0)
            {
                _connected = false;
                return false;
            }
            var stop = new ManualResetEventSlim(false);
            _stop = stop;
            var pump = new Thread(() => Pump(connection, stop))
            {
                IsBackground = true,
                Name = "Voice tap",
                Priority = ThreadPriority.Lowest,
            };
            _pumps.RemoveAll(t => !t.IsAlive);
            _pumps.Add(pump);
            pump.Start();
            return true;
        }
    }

    /// <summary>Revokes the listener's microphone, closes the tap and ends the pump. Safe to call at any time.</summary>
    public void Disconnect() => DisconnectCore(null);

    void DisconnectCore(int? onlyConnection)
    {
        long token;
        ManualResetEventSlim? stop;
        lock (_gate)
        {
            if (onlyConnection is { } c && c != _connection) return;
            bool wasConnected = _connected;
            _connected = false;
            _connection++;
            _authorization = 0;
            token = _token;
            _token = 0;
            stop = _stop;
            _stop = null;
            if (wasConnected) _trigger.SetMicAuthorized(false);
        }
        if (token != 0) _source.Close(token);
        stop?.Set();
    }

    void Pump(int connection, ManualResetEventSlim stop)
    {
        var buffer = new float[ReadSamples];
        long token = 0;
        try
        {
            while (!stop.IsSet)
            {
                if (!_trigger.Listening)
                {
                    if (token != 0)
                    {
                        ReleaseToken(connection, token);    // nothing listens: free the tap until something does
                        token = 0;
                    }
                    stop.Wait(IdleInterval);
                    continue;
                }
                if (token == 0)
                {
                    token = _source.Open();
                    if (token == 0)
                    {
                        DisconnectCore(connection);         // the recording no longer has a microphone
                        return;
                    }
                    lock (_gate)
                    {
                        if (connection != _connection)
                        {
                            Close(token);
                            token = 0;
                            return;
                        }
                        _token = token;
                    }
                }
                int n = _source.Read(token, buffer, out long dropped);
                if (n < 0)
                {
                    DisconnectCore(connection);             // closed, replaced or the recording stopped: fail closed
                    return;
                }
                if (dropped > 0) Interlocked.Add(ref _tapDropped, dropped);
                if (n > 0)
                {
                    lock (_gate)
                    {
                        if (connection != _connection) return;
                        _trigger.Feed(buffer.AsSpan(0, Math.Min(n, buffer.Length)));
                    }
                    Interlocked.Add(ref _samplesFed, n);
                }
                if (n < buffer.Length) stop.Wait(ReadInterval);
            }
        }
        catch (Exception ex)
        {
            _diagnostic?.Invoke($"Voice tap failed: {ex.GetType().Name}");
            DisconnectCore(connection);
        }
        finally
        {
            if (token != 0) ReleaseToken(connection, token);
        }
    }

    void ReleaseToken(int connection, long token)
    {
        lock (_gate)
        {
            if (connection == _connection && _token == token) _token = 0;
        }
        Close(token);
    }

    void Close(long token)
    {
        try
        {
            _source.Close(token);
        }
        catch (Exception ex)
        {
            _diagnostic?.Invoke($"Voice tap close failed: {ex.GetType().Name}");
        }
    }

    /// <summary>The listener heard the phrase under <paramref name="authorization"/>; saves only if that is still this connection's.</summary>
    internal void OnTriggered(int authorization)
    {
        lock (_gate)
        {
            if (_disposed || !_optedIn || !_connected || authorization == 0 || authorization != _authorization)
            {
                Interlocked.Increment(ref _suppressed);
                return;
            }
            Interlocked.Increment(ref _saves);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _save().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _diagnostic?.Invoke($"Voice clip save failed: {ex.GetType().Name}");
            }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;                           // no connection can start from here on
            _optedIn = false;
        }
        Disconnect();
        Thread[] pumps;
        lock (_gate)
        {
            pumps = [.. _pumps];
            _pumps.Clear();
        }
        _trigger.TriggeredInAuthorization -= OnTriggered;
        foreach (var pump in pumps)
            if (pump != Thread.CurrentThread) pump.Join(JoinTimeout);
        if (_ownsTrigger) _trigger.Dispose();
    }
}
