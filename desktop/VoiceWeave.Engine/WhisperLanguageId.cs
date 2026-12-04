using SherpaOnnx;

namespace VoiceWeave.Engine;

/// <summary>Spoken-language identification with Whisper-base (int8) through sherpa-onnx: about 0.4 s for a few seconds of speech.</summary>
public sealed class WhisperLanguageId : ILanguageIdentifier, IDisposable
{
    public static readonly ModelSpec[] Files =
    {
        new("language-id/base-encoder.int8.onnx", Url("base-encoder.int8.onnx"), "0b8fb1304b6109976038efff5ace81720e00386f3ff6b54ee8c75291ca0a1e11", 29_120_534),
        new("language-id/base-decoder.int8.onnx", Url("base-decoder.int8.onnx"), "9759d217388a01b3a4c7c15533201067b48ae819c4daafc8624e64b9409dc02d", 130_672_026),
        new("language-id/base-tokens.txt", Url("base-tokens.txt"), "b34b360dbb493e781e479794586d661700670d65564001f23024971d1f2fa126", 816_730),
    };

    private static string Url(string file) => "https://huggingface.co/csukuangfj/sherpa-onnx-whisper-base/resolve/main/" + file;

    private readonly SpokenLanguageIdentification _slid;

    public WhisperLanguageId(string modelDir, int threads = 4)
    {
        var dir = Path.Combine(modelDir, "language-id");
        var config = new SpokenLanguageIdentificationConfig();
        config.Whisper.Encoder = Path.Combine(dir, "base-encoder.int8.onnx");
        config.Whisper.Decoder = Path.Combine(dir, "base-decoder.int8.onnx");
        config.NumThreads = threads;
        config.Debug = 0;
        _slid = new SpokenLanguageIdentification(config);
    }

    public string Identify(float[] pcm16k)
    {
        // Whisper looks at the first 30 seconds only, which is plenty for one stretch of speech.
        using var stream = _slid.CreateStream();
        stream.AcceptWaveform(16000, pcm16k);
        return _slid.Compute(stream).Lang;
    }

    public void Dispose() => _slid.Dispose();
}

/// <summary>
/// Downloads (once) and loads the language-ID model; auto modes fall back to English until it is ready.
/// Like the recognisers it is released after a while unused (<see cref="UnloadIdle"/>) and loads again when asked for.
/// </summary>
public sealed class LanguageIdManager(ModelManager models, string modelDir, IReadOnlyList<ModelSpec> files,
    Func<string, ILanguageIdentifier> create) : IDisposable
{
    private readonly object _gate = new();
    private Task<ILanguageIdentifier>? _load;
    private bool _everReady;
    private long _lastUse = Environment.TickCount64;
    private int _busy;
    private Timer? _timer;
    private Handle? _handle;

    /// <summary>Raised after the model was released, so the caller can hand the freed memory back to Windows.</summary>
    public event Action? Unloaded;

    /// <summary>How long the model may sit unused before it is released. <see cref="Timeout.InfiniteTimeSpan"/> keeps it loaded for good.</summary>
    public TimeSpan IdleUnload
    {
        set
        {
            lock (_gate)
            {
                _timer?.Dispose();
                _timer = null;
                if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan) return;
                var period = TimeSpan.FromSeconds(Math.Clamp(value.TotalSeconds / 4, 5, 30));
                _timer = new Timer(_ => UnloadIdle(value), null, period, period);
            }
        }
    }

    public Task EnsureReadyAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _lastUse = Environment.TickCount64;
            if (_load is { IsFaulted: false, IsCanceled: false }) return _load;
            return _load = LoadAsync(progress, ct);
        }
    }

    /// <summary>Makes sure the files are on disk (downloading them the first time) without loading the model into memory.</summary>
    public async Task EnsureDownloadedAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var total = Math.Max(1, files.Sum(f => f.Size));
        long done = 0;
        foreach (var spec in files)
        {
            var before = done;
            var size = spec.Size;
            await models.EnsureAsync(spec, modelDir, new Relay(p => progress?.Report(Math.Min(1.0, (before + p * size) / total))), ct);
            done += spec.Size;
        }
        progress?.Report(1.0);
    }

    /// <summary>The identifier once it has been loaded, otherwise null. It stays usable after an unload: it loads the model again when asked.</summary>
    public ILanguageIdentifier? Current
    {
        get
        {
            lock (_gate)
            {
                if (_load is { IsCompletedSuccessfully: true }) _everReady = true;
                return _everReady ? _handle ??= new Handle(this) : null;
            }
        }
    }

    /// <summary>Releases the model if it has not been used for <paramref name="idleFor"/> and is not identifying right now.</summary>
    public bool UnloadIdle(TimeSpan idleFor)
    {
        ILanguageIdentifier? released;
        lock (_gate)
        {
            if (_load is not { IsCompletedSuccessfully: true } || _busy > 0) return false;
            if (Environment.TickCount64 - _lastUse < idleFor.TotalMilliseconds) return false;
            released = _load.Result;
            _load = null;
        }
        (released as IDisposable)?.Dispose();
        Unloaded?.Invoke();
        return true;
    }

    private string Run(float[] pcm16k)
    {
        while (true)
        {
            ILanguageIdentifier? identifier = null;
            lock (_gate)
            {
                if (_load is { IsCompletedSuccessfully: true })
                {
                    identifier = _load.Result;
                    _busy++; // not released while this is above zero
                    _lastUse = Environment.TickCount64;
                }
            }
            if (identifier == null)
            {
                EnsureReadyAsync().GetAwaiter().GetResult(); // released while idle: load it again
                continue;
            }
            try { return identifier.Identify(pcm16k); }
            finally
            {
                lock (_gate)
                {
                    _busy--;
                    _lastUse = Environment.TickCount64;
                }
            }
        }
    }

    private sealed class Handle(LanguageIdManager owner) : ILanguageIdentifier
    {
        public string Identify(float[] pcm16k) => owner.Run(pcm16k);
    }

    private async Task<ILanguageIdentifier> LoadAsync(IProgress<double>? progress, CancellationToken ct)
    {
        var total = Math.Max(1, files.Sum(f => f.Size));
        long done = 0;
        foreach (var spec in files)
        {
            var before = done;
            var size = spec.Size;
            await models.EnsureAsync(spec, modelDir, new Relay(p => progress?.Report(Math.Min(1.0, (before + p * size) / total))), ct);
            done += spec.Size;
        }
        progress?.Report(1.0);
        return await Task.Run(() =>
        {
            var identifier = create(modelDir);
            identifier.Identify(new float[16000]); // warm-up: the first run is slower than the rest
            return identifier;
        }, ct);
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_gate)
        {
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
        lock (_gate)
        {
            if (_load is { IsCompletedSuccessfully: true } && _load.Result is IDisposable d) d.Dispose();
            _load = null;
        }
    }

    private sealed class Relay(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
