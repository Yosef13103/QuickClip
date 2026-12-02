// Adapted from Kairos 1.1.2 (2df7237c) src/Kairos/Engine/Voice/VoiceTrigger.cs,
// GPL-2.0-or-later, used here under GPL-3.0. Changes: one phrase that saves a clip (Kairos's
// screenshot phrase is deliberately not carried over); nothing is heard without an explicit
// microphone authorization, and revoking it cancels a recording or test, drops queued audio and
// enrollment samples and stops the worker; the worker exits and unloads the models whenever
// nothing is listening; queued audio is bounded by samples, not blocks; model files are pinned
// (SpeechModels) and a refused model is reported once instead of retried; diagnostics go to an
// injected callback, numbers only, never audio; a trigger carries the authorization it was heard
// under, so a listener can refuse one decided just before a revoke.

namespace QuickClip.Recording.Voice;

/// <summary>What a settings page would show about voice clipping.</summary>
/// <param name="Mode">"idle", "enrolling" or "testing".</param>
/// <param name="Message">A text key for the last enrollment result, or null.</param>
/// <param name="ModelProblem">Why the models were refused or failed to load, or null.</param>
public sealed record VoiceStatus(
    bool Available, bool HasPhrase, string Mode, int Samples, string? Message,
    double? LastScore, bool LastMatch, double Threshold, string? ModelProblem = null);

/// <summary>
/// The voice clip listener. An explicitly authorized microphone tap calls <see cref="Feed"/>; a lowest-priority
/// worker thread resamples, runs the voice detector and, at the end of each utterance, compares it with the
/// recorded phrase. Nothing runs, and no model is loaded, unless the microphone is authorized and voice clipping
/// is on with a phrase, or the user is recording or testing one. Recording and testing never save a clip.
/// </summary>
public sealed class VoiceTrigger : IDisposable
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);
    static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(90);
    /// <summary>About 4 s of 48 kHz mono; older audio is dropped.</summary>
    public const int MaxQueuedSamples = 4 * 48000;

    readonly string _modelsDir, _dataDir;
    readonly Action<string>? _diagnostic;
    readonly object _gate = new();
    readonly Queue<float[]> _queue = new();
    readonly AutoResetEvent _wake = new(false);
    readonly List<float[]> _samples = [];
    int _queuedSamples;
    Thread? _worker;
    bool _stopping, _disposed;

    VoicePhrase? _phrase;
    bool _phraseOnDisk;
    /// <summary>How many times loose samples (<see cref="VoicePhrase.TightSpread"/>) were asked again in this recording.</summary>
    int _looseRetries;
    bool _enabled, _micAuthorized;
    VoiceSensitivity _sensitivity = VoiceSensitivity.Normal;
    string _mode = "idle";
    string? _message, _modelProblem;
    double? _lastScore, _lastThreshold;
    bool _lastMatch;
    DateTime _lastMatchAt;

    /// <summary>A match stays shown this long: a later start inside the same words (a pause in the phrase) does not hide it.</summary>
    static readonly TimeSpan MatchShown = TimeSpan.FromSeconds(2);
    DateTime _lastTrigger = DateTime.MinValue;
    DateTime _testStarted;
    int _generation;                                    // bumps on every mode change so stale audio is ignored
    int _authorization;                                 // bumps on every SetMicAuthorized call

    long _blocks, _chunks, _dropped;
    int _loadedModels;
    /// <summary>Microphone blocks accepted, 32 ms chunks analysed and samples dropped by the queue bound.</summary>
    public long BlocksReceived => Interlocked.Read(ref _blocks);
    public long ChunksAnalysed => Interlocked.Read(ref _chunks);
    public long SamplesDropped => Interlocked.Read(ref _dropped);
    /// <summary>The models are in memory (only while a worker is listening).</summary>
    public bool ModelsLoaded => Volatile.Read(ref _loadedModels) > 0;

    public bool WorkerRunning
    {
        get
        {
            lock (_gate)
                return _worker != null;
        }
    }

    public int QueuedSamples
    {
        get
        {
            lock (_gate)
                return _queuedSamples;
        }
    }

    /// <summary>Test mode logs every score; listening logs only near matches, not every sentence the user says.</summary>
    public static bool ShouldLog(string mode, double score, double threshold) => mode == "testing" || score < 1.5 * threshold;

    /// <summary>Raised on the worker thread when the phrase is heard outside its cooldown while listening (never while recording or testing).</summary>
    public event Action? Triggered;

    /// <summary>
    /// <see cref="Triggered"/>, with the authorization (see <see cref="SetMicAuthorized"/>) the phrase was heard under:
    /// a listener can refuse a trigger that was decided just before its microphone was revoked or switched.
    /// </summary>
    public event Action<int>? TriggeredInAuthorization;

    public VoiceTrigger(string modelsDir, string dataDir, Action<string>? diagnostic = null)
    {
        _modelsDir = modelsDir;
        _dataDir = dataDir;
        _diagnostic = diagnostic;
        _phraseOnDisk = VoicePhrase.HasSamples(dataDir);
    }

    /// <summary>Whether microphone audio is wanted right now.</summary>
    public bool Listening
    {
        get
        {
            lock (_gate)
                return ListeningLocked();
        }
    }

    bool ListeningLocked()
    {
        if (_mode == "testing" && DateTime.UtcNow - _testStarted > TestTimeout)
            _mode = "idle";
        return !_disposed && _micAuthorized && (_mode != "idle" || (_enabled && _phraseOnDisk));
    }

    public void Configure(bool enabled, VoiceSensitivity sensitivity)
    {
        lock (_gate)
        {
            _phraseOnDisk = VoicePhrase.HasSamples(_dataDir);
            _enabled = enabled;
            _sensitivity = sensitivity;
            EnsureWorkerLocked();
        }
        _wake.Set();
    }

    /// <summary>
    /// Only an explicitly authorized microphone is heard. Revoking cancels a recording or test, forgets unsaved
    /// samples and queued audio, and lets the worker stop and unload the models. Returns this authorization's
    /// number: every call starts a new one (0 once disposed).
    /// </summary>
    public int SetMicAuthorized(bool authorized)
    {
        int authorization;
        lock (_gate)
        {
            if (_disposed)
                return 0;
            _micAuthorized = authorized;
            authorization = ++_authorization;
            if (!authorized)
                ResetLocked("idle", clearSamples: true);
            EnsureWorkerLocked();
        }
        _wake.Set();
        return authorization;
    }

    /// <summary>Microphone audio at 48 kHz (one channel). Cheap; dropped unless something is listening.</summary>
    public void Feed(ReadOnlySpan<float> samples48k)
    {
        if (samples48k.IsEmpty || !Listening)
            return;
        var copy = samples48k.Length > MaxQueuedSamples ? samples48k[^MaxQueuedSamples..].ToArray() : samples48k.ToArray();
        lock (_gate)
        {
            if (!ListeningLocked())
                return;
            Interlocked.Increment(ref _blocks);
            Interlocked.Add(ref _dropped, samples48k.Length - copy.Length);
            _queue.Enqueue(copy);
            _queuedSamples += copy.Length;
            while (_queuedSamples > MaxQueuedSamples)
            {
                int n = _queue.Dequeue().Length;
                _queuedSamples -= n;
                Interlocked.Add(ref _dropped, n);
            }
            _wake.Set();
        }
    }

    /// <summary>Records the phrase (three samples). Refused without an authorized microphone.</summary>
    public bool StartEnroll()
    {
        lock (_gate)
        {
            if (_disposed || !_micAuthorized)
                return false;
            ResetLocked("enrolling", clearSamples: true);
            EnsureWorkerLocked();
        }
        _wake.Set();
        return true;
    }

    /// <summary>Says whether the phrase is heard, without saving. Refused without a phrase or an authorized microphone.</summary>
    public bool StartTest()
    {
        lock (_gate)
        {
            _phraseOnDisk = VoicePhrase.HasSamples(_dataDir);
            if (_disposed || !_micAuthorized || !_phraseOnDisk)
                return false;
            _testStarted = DateTime.UtcNow;
            ResetLocked("testing", clearSamples: false);
            EnsureWorkerLocked();
        }
        _wake.Set();
        return true;
    }

    public void Cancel()
    {
        lock (_gate)
            ResetLocked("idle", clearSamples: true);
        _wake.Set();
    }

    public void DeletePhrase()
    {
        lock (_gate)
        {
            VoicePhrase.DeleteSamples(_dataDir);
            _phrase = null;
            _phraseOnDisk = false;
            ResetLocked("idle", clearSamples: true);
        }
        _wake.Set();
    }

    public VoiceStatus Status()
    {
        lock (_gate)
        {
            ListeningLocked();                          // expires a test past its timeout
            if (_mode != "enrolling")
                _phraseOnDisk = VoicePhrase.HasSamples(_dataDir);
            return new VoiceStatus(_micAuthorized && _modelProblem == null, _phraseOnDisk, _mode, _samples.Count, _message,
                _lastScore, _lastMatch, _lastThreshold ?? Threshold(_phrase), _modelProblem);
        }
    }

    void ResetLocked(string mode, bool clearSamples)
    {
        _mode = mode;
        _message = null;
        _lastScore = null;
        _lastThreshold = null;
        _lastMatch = false;
        _generation++;
        _queue.Clear();
        _queuedSamples = 0;
        if (clearSamples)
        {
            _samples.Clear();
            _looseRetries = 0;
        }
    }

    void EnsureWorkerLocked()
    {
        if (_worker != null || !ListeningLocked())
            return;
        // Below the game and the capture threads: the models never go first.
        _worker = new Thread(Run) { IsBackground = true, Name = "Voice clip", Priority = ThreadPriority.Lowest };
        _worker.Start();
    }

    void Run()
    {
        // The models belong to this worker: loaded on the first audio, disposed when it stops.
        SpeechModels? models = null;
        bool loadTried = false;
        var resampler = new Resampler48To16();
        var segmenter = new VoiceSegmenter();
        bool headSet = false;
        VadState? vad = null;
        var pending = new List<float>();
        var chunk = new float[VoiceSegmenter.Chunk]; // filled for each chunk (the segmenter keeps its own copies)
        int generation = -1;
        try
        {
            while (true)
            {
                _wake.WaitOne(500);
                while (true)
                {
                    float[] block;
                    lock (_gate)
                    {
                        if (_stopping || !ListeningLocked())
                        {
                            _queue.Clear();
                            _queuedSamples = 0;
                            _worker = null;
                            return;
                        }
                        if (_queue.Count == 0)
                            break;
                        block = _queue.Dequeue();
                        _queuedSamples -= block.Length;
                        if (_generation != generation)
                        {
                            // New mode: forget half-heard speech from before.
                            generation = _generation;
                            resampler = new Resampler48To16();
                            segmenter = _mode == "enrolling"
                                ? new VoiceSegmenter(enrolling: true)
                                : new VoiceSegmenter();
                            headSet = false;
                            vad = null;
                            pending.Clear();
                        }
                    }
                    try
                    {
                        if (models == null)
                        {
                            if (loadTried)
                                continue;
                            loadTried = true;
                            models = Load();
                            if (models == null)
                                continue;
                        }
                        vad ??= models.NewVad();
                        if (!headSet)
                        {
                            // Listening checks the start of what is said, as long as the recorded phrase.
                            segmenter.HeadChunks = HeadChunks(models);
                            headSet = true;
                        }
                        pending.AddRange(resampler.Process(block));
                        int used = 0;
                        for (; used + VoiceSegmenter.Chunk <= pending.Count; used += VoiceSegmenter.Chunk)
                        {
                            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pending).Slice(used, VoiceSegmenter.Chunk).CopyTo(chunk);
                            Interlocked.Increment(ref _chunks);
                            foreach (var segment in segmenter.Push(chunk, models.SpeechProbability(vad, chunk)))
                                Handle(models, segment, generation);
                        }
                        pending.RemoveRange(0, used);
                    }
                    catch (Exception e)
                    {
                        Diagnose($"voice clip: {e.GetType().Name}");
                    }
                }
            }
        }
        finally
        {
            if (models != null)
            {
                models.Dispose();
                Interlocked.Decrement(ref _loadedModels);
            }
        }
    }

    SpeechModels? Load()
    {
        try
        {
            var models = new SpeechModels(_modelsDir);
            Interlocked.Increment(ref _loadedModels);
            lock (_gate)
                _modelProblem = null;
            return models;
        }
        catch (Exception e)
        {
            string problem = e is InvalidDataException ? e.Message : $"model-load-failed {e.GetType().Name}";
            lock (_gate)
                _modelProblem = problem;
            Diagnose($"voice clip: {problem}");
            return null;
        }
    }

    void Handle(SpeechModels models, float[] segment, int generation)
    {
        string mode;
        lock (_gate)
        {
            if (generation != _generation)
                return;
            mode = _mode;
        }

        if (mode == "enrolling")
        {
            List<float[]> earlier, three;
            lock (_gate)
                earlier = [.. _samples];
            var problem = VoicePhrase.Check(models, segment, earlier);
            lock (_gate)
            {
                if (generation != _generation)
                    return;
                if (problem != EnrollProblem.None)
                {
                    _message = problem switch
                    {
                        EnrollProblem.TooShort => "voice.err.short",
                        EnrollProblem.TooLong => "voice.err.long",
                        _ => "voice.err.different",
                    };
                    return;
                }
                _samples.Add(VoicePhrase.Trim(segment));
                _message = null;
                if (_samples.Count < 3)
                    return;
                three = [.. _samples];
            }
            var built = VoicePhrase.Build(models, three);
            string note;
            lock (_gate)
            {
                if (generation != _generation)
                    return;
                var verdict = VoicePhrase.Verdict(built.Spread, _looseRetries);
                if (verdict == EnrollVerdict.SayAgain)
                {
                    // Three samples too unlike each other: the one furthest from the other two is said again.
                    if (built.Spread <= VoicePhrase.MaxSpread)
                        _looseRetries++;
                    note = $"voice phrase: samples {built.Spread:F3} apart (kept at once up to {VoicePhrase.TightSpread:F3}, never past {VoicePhrase.MaxSpread:F3}): sample {built.WorstSample + 1} again";
                    _samples.RemoveAt(built.WorstSample);
                    _message = "voice.err.notAlike";
                }
                else
                {
                    VoicePhrase.SaveSamples(_dataDir, _samples);
                    _phrase = built;
                    _phraseOnDisk = true;
                    note = PhraseNote(built);
                    _samples.Clear();
                    _looseRetries = 0;
                    _mode = "idle";
                    _message = verdict == EnrollVerdict.KeepLoose ? "voice.enrolledLoose" : "voice.enrolled";
                    _generation++;
                }
            }
            Diagnose(note);
            return;
        }

        var phrase = PhraseFor(models);
        if (phrase == null)
            return;
        double score = phrase.ScoreAtStart(models, segment, VoiceSegmenter.PhraseStartsWithin);
        bool trigger = false;
        int authorization = 0;
        string? line = null;
        lock (_gate)
        {
            if (generation != _generation)
                return;
            authorization = _authorization;
            double threshold = Threshold(phrase);
            bool heard = VoiceRouting.Heard(score, threshold);
            // What a test shows; a match stays shown for a moment.
            if (heard || !_lastMatch || DateTime.UtcNow - _lastMatchAt >= MatchShown)
            {
                _lastScore = score;
                _lastThreshold = threshold;
                _lastMatch = heard;
                if (heard)
                    _lastMatchAt = DateTime.UtcNow;
            }
            // Numbers only (no audio): lets the thresholds be tuned against real voices.
            if (ShouldLog(mode, score, threshold))
                line = $"voice {mode}: phrase score {score:F3} (threshold {threshold:F3}) over {segment.Length / (double)SpeechModels.SampleRate:F1} s";
            if (mode == "idle" && _enabled && _micAuthorized && !_disposed && heard && VoiceRouting.Ready(_lastTrigger, DateTime.UtcNow))
            {
                _lastTrigger = DateTime.UtcNow;
                trigger = true;
            }
        }
        if (line != null)
            Diagnose(line);
        if (trigger)
        {
            Triggered?.Invoke();
            TriggeredInAuthorization?.Invoke(authorization);
        }
    }

    /// <summary>How much of what is said listening checks: as long as the recorded phrase (none yet: the most).</summary>
    int HeadChunks(SpeechModels models)
    {
        double seconds = PhraseFor(models)?.Seconds ?? 0;
        return seconds > 0 ? VoiceSegmenter.HeadFor(seconds) : VoiceSegmenter.MaxSpeechChunks;
    }

    /// <summary>The phrase, built from its samples on first use; null when it is not recorded.</summary>
    VoicePhrase? PhraseFor(SpeechModels models)
    {
        lock (_gate)
        {
            if (!_phraseOnDisk)
                return null;
            if (_phrase is { } cached)
                return cached;
        }
        var samples = VoicePhrase.LoadSamples(_dataDir);
        var built = samples.Count == 3 ? VoicePhrase.Build(models, samples) : null;
        if (built != null)
            Diagnose(PhraseNote(built));
        lock (_gate)
            return _phrase ??= built;
    }

    /// <summary>The cut-off for the current sensitivity, widened for a voice whose samples vary more. Call under the lock.</summary>
    double Threshold(VoicePhrase? phrase) => VoiceThresholds.Threshold(_sensitivity, phrase?.Spread ?? 0);

    static string PhraseNote(VoicePhrase phrase) =>
        $"voice phrase: spread {phrase.Spread:F3}; thresholds strict {VoiceThresholds.Threshold(VoiceSensitivity.Strict, phrase.Spread):F3}, " +
        $"normal {VoiceThresholds.Threshold(VoiceSensitivity.Normal, phrase.Spread):F3}, easy {VoiceThresholds.Threshold(VoiceSensitivity.Easy, phrase.Spread):F3}";

    void Diagnose(string line)
    {
        try
        {
            _diagnostic?.Invoke(line);
        }
        catch
        {
            // A diagnostic sink must never stop the listener.
        }
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _stopping = true;
            ResetLocked("idle", clearSamples: true);
            worker = _worker;
        }
        _wake.Set();
        if (worker == null || worker.Join(5000))
            _wake.Dispose();
    }
}
