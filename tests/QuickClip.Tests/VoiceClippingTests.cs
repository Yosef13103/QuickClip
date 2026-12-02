// Voice clipping on a recording's selected microphone stem: a synthetic tap stands in for the native one, so these
// open no device. The fixture-gated tests at the end reuse the pinned models and fixtures (see VoiceFixtureTests.cs).

using System.Diagnostics;
using System.Runtime.InteropServices;
using QuickClip.Recording;
using QuickClip.Recording.Voice;
using Xunit.Abstractions;

namespace QuickClip.Tests;

/// <summary>A synthetic microphone stem with the native tap's rules: tokens, a 4 s bound that drops the oldest, nothing kept while closed.</summary>
internal sealed class FakeVoiceMic : IVoiceMicSource
{
    public const int Capacity = 4 * 48000;
    readonly object _lock = new();
    readonly Queue<float> _ring = new();
    long _next, _token, _dropped;
    bool _hasMic = true, _failOpen;
    int _opens, _closes, _reads;

    public bool HasMic { get { lock (_lock) return _hasMic; } set { lock (_lock) _hasMic = value; } }
    public bool FailOpen { get { lock (_lock) return _failOpen; } set { lock (_lock) _failOpen = value; } }
    public bool IsOpen { get { lock (_lock) return _token != 0; } }
    public int Opens { get { lock (_lock) return _opens; } }
    public int Closes { get { lock (_lock) return _closes; } }
    public int Reads { get { lock (_lock) return _reads; } }
    public int Buffered { get { lock (_lock) return _ring.Count; } }

    public bool Available() => HasMic;

    public long Open()
    {
        lock (_lock)
        {
            if (_failOpen || !_hasMic) return 0;
            _ring.Clear();
            _dropped = 0;
            _opens++;
            return _token = ++_next;
        }
    }

    public int Read(long token, float[] buffer, out long dropped)
    {
        lock (_lock)
        {
            dropped = 0;
            if (token == 0 || token != _token) return -1;
            _reads++;
            int n = Math.Min(_ring.Count, buffer.Length);
            for (int i = 0; i < n; i++) buffer[i] = _ring.Dequeue();
            dropped = _dropped;
            _dropped = 0;
            return n;
        }
    }

    public void Close(long token)
    {
        lock (_lock)
        {
            if (token == 0 || token != _token) return;
            _token = 0;
            _ring.Clear();
            _ring.TrimExcess();
            _closes++;
        }
    }

    /// <summary>What the audio thread would hand over; false (and nothing kept) while closed.</summary>
    public bool Push(ReadOnlySpan<float> mono)
    {
        lock (_lock)
        {
            if (_token == 0) return false;
            foreach (var s in mono) _ring.Enqueue(s);
            while (_ring.Count > Capacity)
            {
                _ring.Dequeue();
                _dropped++;
            }
            return true;
        }
    }

    /// <summary>The recording stopped or switched source underneath the reader.</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _token = 0;
            _ring.Clear();
        }
    }
}

internal static class VoiceWait
{
    public static bool For(Func<bool> condition, int ms = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return condition();
    }
}

public sealed class VoiceClippingTests
{
    /// <summary>A listener that wants audio whenever its microphone is authorized: on, with a phrase on disk, no models.</summary>
    sealed class Rig : IDisposable
    {
        public readonly string Dir = VoiceFixtures.TempDir();
        public readonly FakeVoiceMic Mic = new();
        public readonly VoiceTrigger Trigger;
        public readonly VoiceClipping Clipping;
        public readonly List<string> Diagnostics = [];
        int _saves;
        public int Saves => Volatile.Read(ref _saves);
        public Func<Task> Save;

        public Rig(bool phrase = true, bool enabled = true, string? modelsDir = null)
        {
            if (phrase) VoicePhrase.SaveSamples(Dir, [new float[8000], new float[8000], new float[8000]]);
            Trigger = new VoiceTrigger(modelsDir ?? Path.Combine(Dir, "no-models"), Dir);
            Trigger.Configure(enabled, VoiceSensitivity.Normal);
            Save = () =>
            {
                Interlocked.Increment(ref _saves);
                return Task.CompletedTask;
            };
            Clipping = new VoiceClipping(Trigger, Mic, () => Save(), d => { lock (Diagnostics) Diagnostics.Add(d); }, ownsTrigger: true);
        }

        public void Dispose()
        {
            Clipping.Dispose();
            if (Directory.Exists(Dir)) Directory.Delete(Dir, recursive: true);
        }
    }

    static void AssertClosed(Rig r)
    {
        Assert.False(r.Clipping.Connected);
        Assert.Equal(0, r.Clipping.Authorization);
        Assert.False(r.Trigger.Listening);
        Assert.True(VoiceWait.For(() => !r.Mic.IsOpen), "tap closed");
        Assert.True(VoiceWait.For(() => r.Clipping.LivePumps == 0), "pump ended");
        Assert.False(r.Mic.Push(new float[480]));
    }

    [Fact]
    public void Nothing_connects_without_the_opt_in_or_a_selected_microphone()
    {
        using var r = new Rig();
        Assert.False(r.Clipping.Connect()); // not opted in: off by default
        Assert.False(r.Trigger.Listening);
        Assert.Equal(0, r.Mic.Opens);

        r.Clipping.OptIn(true);
        r.Mic.HasMic = false;               // the recording captures no microphone
        Assert.False(r.Clipping.Connect());
        Assert.False(r.Trigger.Listening);
        Assert.Equal(0, r.Mic.Opens);
        Assert.Equal(0, r.Clipping.LivePumps);
    }

    [Fact]
    public void A_connection_hears_only_the_tap_and_disconnecting_revokes_closes_and_ends_the_pump()
    {
        using var r = new Rig();
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        Assert.True(r.Trigger.Listening);
        Assert.NotEqual(0, r.Clipping.Authorization);
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen), "tap opened");
        Assert.Equal(1, r.Mic.Opens);

        Assert.True(r.Mic.Push(new float[4800]));
        Assert.True(VoiceWait.For(() => r.Clipping.SamplesFed == 4800), "samples reach the listener");
        Assert.True(VoiceWait.For(() => r.Trigger.BlocksReceived >= 1));

        r.Clipping.Disconnect();
        AssertClosed(r);
        Assert.Equal(1, r.Mic.Closes);
        long fed = r.Clipping.SamplesFed;
        Thread.Sleep(150);
        Assert.Equal(fed, r.Clipping.SamplesFed);
        r.Clipping.Disconnect();            // idempotent
        Assert.Equal(1, r.Mic.Closes);
    }

    [Fact]
    public void Opting_out_and_disposing_fail_closed_and_refuse_a_later_connect()
    {
        using var r = new Rig();
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen));
        r.Clipping.OptIn(false);
        AssertClosed(r);
        Assert.False(r.Clipping.Connect());

        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen));
        r.Clipping.Dispose();
        Assert.False(r.Mic.IsOpen);
        Assert.Equal(0, r.Clipping.LivePumps);
        Assert.False(r.Clipping.Connect());
        r.Clipping.OptIn(true);
        Assert.False(r.Clipping.Connect());
        Assert.Equal(0, r.Trigger.SetMicAuthorized(true)); // the owned listener was disposed with it
    }

    [Fact]
    public void The_tap_is_closed_and_freed_while_nothing_listens_and_reopened_empty_when_something_does()
    {
        using var r = new Rig(enabled: false);
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        Assert.False(r.Trigger.Listening);  // voice clipping off: authorized but not listening
        Thread.Sleep(300);
        Assert.Equal(0, r.Mic.Opens);
        Assert.Equal(1, r.Clipping.LivePumps);

        r.Clipping.Configure(true, VoiceSensitivity.Normal);
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen), "opened once listening");
        Assert.True(r.Mic.Push(new float[960]));
        Assert.True(VoiceWait.For(() => r.Clipping.SamplesFed == 960));

        r.Clipping.Configure(false, VoiceSensitivity.Normal);
        Assert.True(VoiceWait.For(() => !r.Mic.IsOpen), "closed while idle");
        Assert.Equal(0, r.Clipping.Token);
        Assert.True(r.Clipping.Connected);  // still connected, holding nothing

        r.Clipping.Configure(true, VoiceSensitivity.Normal);
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen && r.Mic.Opens == 2), "reopened");
        Assert.Equal(0, r.Mic.Buffered);
    }

    [Fact]
    public void A_tap_that_stops_working_or_cannot_open_disconnects()
    {
        using var r = new Rig();
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen));
        r.Mic.Invalidate();                 // source switched or recording stopped underneath
        Assert.True(VoiceWait.For(() => !r.Clipping.Connected), "fails closed");
        AssertClosed(r);

        r.Mic.FailOpen = true;
        Assert.True(r.Clipping.Connect());
        Assert.True(VoiceWait.For(() => !r.Clipping.Connected), "fails closed when the tap will not open");
        AssertClosed(r);
    }

    [Fact]
    public void Tap_overflow_drops_the_oldest_and_is_counted()
    {
        using var r = new Rig(enabled: false);
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        var token = r.Mic.Open();           // hold a tap the pump does not read: nothing listens
        var audio = new float[FakeVoiceMic.Capacity + 4800];
        for (int i = 0; i < audio.Length; i++) audio[i] = i;
        Assert.True(r.Mic.Push(audio));
        Assert.Equal(FakeVoiceMic.Capacity, r.Mic.Buffered);
        var buffer = new float[16];
        Assert.Equal(16, r.Mic.Read(token, buffer, out long dropped));
        Assert.Equal(4800, dropped);
        Assert.Equal(4800f, buffer[0]);     // the oldest went first
        r.Mic.Close(token);

        // Through the pump: a burst larger than the bound reaches the listener bounded, with the loss counted.
        r.Clipping.Configure(true, VoiceSensitivity.Normal);
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen));
        Assert.True(r.Mic.Push(new float[FakeVoiceMic.Capacity + 9600]));
        Assert.True(VoiceWait.For(() => r.Clipping.SamplesFed == FakeVoiceMic.Capacity && r.Mic.Buffered == 0),
            $"fed {r.Clipping.SamplesFed}");
        Assert.True(VoiceWait.For(() => r.Clipping.TapDropped == 9600), $"dropped {r.Clipping.TapDropped}");
        Assert.InRange(r.Trigger.QueuedSamples, 0, VoiceTrigger.MaxQueuedSamples);
    }

    [Fact]
    public void Only_a_trigger_heard_under_the_current_connection_saves()
    {
        using var r = new Rig();
        r.Clipping.OptIn(true);
        r.Clipping.OnTriggered(1);          // nothing connected
        Assert.Equal(0, r.Saves);

        Assert.True(r.Clipping.Connect());
        int first = r.Clipping.Authorization;
        r.Clipping.OnTriggered(first);
        Assert.True(VoiceWait.For(() => r.Saves == 1), "the current connection saves");
        r.Clipping.OnTriggered(0);
        r.Clipping.OnTriggered(first - 1);
        r.Clipping.OnTriggered(first + 1);

        Assert.True(r.Clipping.Connect());  // a new connection (source switch) makes the earlier one stale
        int second = r.Clipping.Authorization;
        Assert.NotEqual(first, second);
        r.Clipping.OnTriggered(first);

        r.Clipping.Disconnect();
        r.Clipping.OnTriggered(second);     // decided just before the revoke
        r.Clipping.OptIn(false);
        r.Clipping.OnTriggered(second);
        Thread.Sleep(100);
        Assert.Equal(1, r.Saves);
        Assert.Equal(1, r.Clipping.Saves);
        Assert.Equal(7, r.Clipping.Suppressed);
    }

    [Fact]
    public void A_failed_save_is_reported_by_type_only()
    {
        using var r = new Rig();
        r.Save = () => throw new IOException("C:\\private\\path");
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        r.Clipping.OnTriggered(r.Clipping.Authorization);
        Assert.True(VoiceWait.For(() => { lock (r.Diagnostics) return r.Diagnostics.Count == 1; }));
        lock (r.Diagnostics)
            Assert.Equal("Voice clip save failed: IOException", r.Diagnostics[0]);
    }

    [Fact]
    public void Racing_connects_disconnects_opt_outs_and_triggers_end_closed_with_no_pump()
    {
        using var r = new Rig();
        r.Clipping.OptIn(true);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        var errors = new List<Exception>();
        void Loop(Action step)
        {
            try
            {
                while (!stop.IsCancellationRequested) step();
            }
            catch (Exception e)
            {
                lock (errors) errors.Add(e);
            }
        }
        var threads = new[]
        {
            new Thread(() => Loop(() => r.Clipping.Connect())),
            new Thread(() => Loop(() => r.Clipping.Connect())),
            new Thread(() => Loop(() => { r.Clipping.Disconnect(); Thread.Yield(); })),
            new Thread(() => Loop(() => r.Mic.Push(new float[480]))),
            new Thread(() => Loop(() => r.Clipping.OnTriggered(r.Clipping.Authorization))),
            new Thread(() => Loop(() => { r.Clipping.OptIn(false); r.Clipping.OptIn(true); })),
        };
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        Assert.Empty(errors);

        r.Clipping.Disconnect();
        AssertClosed(r);
        lock (r.Diagnostics) Assert.Empty(r.Diagnostics);
        Assert.True(VoiceWait.For(() => r.Saves == r.Clipping.Saves), "requested saves ran");
        long requested = r.Clipping.Saves;
        r.Clipping.OnTriggered(r.Clipping.Authorization);
        Thread.Sleep(50);
        Assert.Equal(requested, r.Clipping.Saves);      // nothing saves once disconnected
        Assert.Equal(requested, (long)r.Saves);
        Assert.True(r.Mic.Opens >= r.Mic.Closes);
    }

    [Fact]
    public void Pump_overhead_per_200ms_read_is_bounded()
    {
        using var r = new Rig(modelsDir: null);
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen));
        // 10 s of synthetic microphone: the pump should keep up well ahead of real time.
        var block = new float[VoiceClipping.ReadSamples];
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
        {
            Assert.True(VoiceWait.For(() => r.Mic.Buffered < FakeVoiceMic.Capacity - block.Length));
            r.Mic.Push(block);
        }
        Assert.True(VoiceWait.For(() => r.Clipping.SamplesFed == 50L * block.Length, 10000), $"fed {r.Clipping.SamplesFed}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"{sw.Elapsed}");
        Assert.Equal(0, r.Clipping.TapDropped);
    }

    // ---- Fixture-gated: the pinned models hearing pinned fixtures through the tap ----

    /// <summary>16 kHz fixture pushed into the tap at 48 kHz, paced so neither bound drops the start while the models load.</summary>
    static void Say(FakeVoiceMic mic, VoiceTrigger v, float[] audio16k, double silenceAfter = 0.8)
    {
        var at48 = new float[(audio16k.Length + (int)(silenceAfter * 16000)) * 3];
        for (int i = 0; i < audio16k.Length; i++)
            at48[3 * i] = at48[3 * i + 1] = at48[3 * i + 2] = audio16k[i];
        for (int i = 0; i < at48.Length; i += 4800)
        {
            Assert.True(VoiceWait.For(() => mic.Buffered + v.QueuedSamples <= 48000, 30000), "the listener keeps up");
            mic.Push(at48.AsSpan(i, Math.Min(4800, at48.Length - i)));
        }
    }

    [VoiceFixtureFact]
    public void Through_the_tap_recording_and_testing_the_phrase_never_save_then_saying_it_saves_once()
    {
        using var r = new Rig(phrase: false, modelsDir: VoiceFixtures.ModelsDir);
        var v = r.Trigger;
        r.Clipping.OptIn(true);
        Assert.True(r.Clipping.Connect());
        Assert.True(v.StartEnroll());
        Assert.True(VoiceWait.For(() => r.Mic.IsOpen));
        for (int n = 1; n <= 3; n++)
        {
            Say(r.Mic, v, VoiceFixtures.Load($"pos_en_v1_r{n}"));
            int expected = n;
            Assert.True(VoiceWait.For(() => v.Status().Samples >= expected || v.Status().HasPhrase, 15000), $"sample {n} ({v.Status().Message})");
        }
        Assert.True(VoiceWait.For(() => v.Status().HasPhrase, 15000), "phrase ready");
        Assert.Equal(0, r.Saves);           // enrollment never saves

        Assert.True(v.StartTest());
        Say(r.Mic, v, VoiceFixtures.Load("pos_en_v1_r0"));
        Assert.True(VoiceWait.For(() => v.Status().LastMatch, 15000), $"test hears it ({v.Status().LastScore})");
        Thread.Sleep(300);
        Assert.Equal(0, r.Saves);           // testing never saves
        v.Cancel();

        Say(r.Mic, v, VoiceFixtures.Load("near_v1_5"));
        Say(r.Mic, v, VoiceFixtures.Load("chat_v1_1"));
        Thread.Sleep(500);
        Assert.Equal(0, r.Saves);           // similar words and chatter

        Say(r.Mic, v, VoiceFixtures.Load("pos_en_v1_r0"));
        Assert.True(VoiceWait.For(() => r.Saves == 1, 15000), $"the phrase saves ({v.Status().LastScore})");
        Say(r.Mic, v, VoiceFixtures.Load("pos_en_v1_r4"));
        Thread.Sleep(1500);
        Assert.Equal(1, r.Saves);           // cooldown

        r.Clipping.Disconnect();
        Assert.False(r.Mic.Push(new float[4800]));
        Assert.True(VoiceWait.For(() => !v.ModelsLoaded && !v.WorkerRunning, 5000), "models unloaded once revoked");
        Assert.Equal(1, r.Saves);
    }
}

public sealed class VoiceTapNativeTests(ITestOutputHelper output)
{
    [Fact]
    public void The_native_tap_is_bounded_never_blocks_the_audio_thread_and_fails_closed()
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_CI") == "1") Assert.True(CaptureEngine.IsAvailable);
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        Assert.Equal(1, qc_test_voice_tap(out double openNs, out double closedNs));
        output.WriteLine($"push per 20 ms block: open {openNs:F0} ns, closed {closedNs:F0} ns");
        Assert.InRange(openNs, 0, 1_000_000);   // far under the 20 ms audio loop
        Assert.InRange(closedNs, 0, 1_000_000);
    }

    [Fact]
    public void Without_a_recording_there_is_no_tap_to_open()
    {
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        if (CaptureEngine.VoiceTapAvailable()) return; // another test's recording is running: not this test's question
        Assert.Equal(0, CaptureEngine.OpenVoiceTap());
        Assert.Equal(-1, CaptureEngine.ReadVoiceTap(1, new float[16], out _));
        CaptureEngine.CloseVoiceTap(1);
    }

    [DllImport("QuickClipCapture.dll")]
    private static extern int qc_test_voice_tap(out double openNsPerBlock, out double closedNsPerBlock);
}
