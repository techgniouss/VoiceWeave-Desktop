namespace VoiceWeave.Engine;

/// <summary>What a language needs: its model files and how to build the recogniser from them.</summary>
public sealed record LanguagePack(Language Language, IReadOnlyList<ModelSpec> Files, Func<string, IAsr> Create);

/// <summary>
/// Downloads (once) and loads the recogniser for a language on demand; concurrent callers share the work.
/// A recogniser holds hundreds of megabytes while loaded, so one that nobody has used for a while is released
/// (<see cref="UnloadIdle"/>) and loads again, from the files already on disk, the next time it is asked for.
/// </summary>
public sealed class EngineManager : IDisposable
{
    private readonly ModelManager _models;
    private readonly string _modelDir;
    private readonly Func<Language, LanguagePack> _packs;
    private readonly object _gate = new();
    private readonly Dictionary<Language, Task<IAsr>> _loads = new();
    private readonly Dictionary<Language, long> _lastUse = new();
    private readonly Dictionary<Language, int> _busy = new();
    private readonly Dictionary<Language, ManagedAsr> _handles = new();
    private Timer? _timer;
    private TimeSpan _idle = Timeout.InfiniteTimeSpan;

    public EngineManager(ModelManager models, string modelDir, Func<Language, LanguagePack> packs)
    {
        _models = models;
        _modelDir = modelDir;
        _packs = packs;
    }

    /// <summary>Raised after one or more recognisers were released, so the caller can hand the freed memory back to Windows.</summary>
    public event Action? Unloaded;

    /// <summary>How long a recogniser may sit unused before it is released. <see cref="Timeout.InfiniteTimeSpan"/> keeps them loaded for good.</summary>
    public TimeSpan IdleUnload
    {
        get { lock (_gate) return _idle; }
        set
        {
            lock (_gate)
            {
                _idle = value;
                _timer?.Dispose();
                _timer = null;
                if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan) return;
                var period = TimeSpan.FromSeconds(Math.Clamp(value.TotalSeconds / 4, 5, 30));
                _timer = new Timer(_ => UnloadIdle(value), null, period, period);
            }
        }
    }

    public Task EnsureReadyAsync(Language language, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_loads.TryGetValue(language, out var existing) && !existing.IsFaulted && !existing.IsCanceled)
            {
                Touch(language); // someone is about to use it: the idle clock starts again
                return existing;
            }
            var load = LoadAsync(language, progress, ct);
            _loads[language] = load;
            Touch(language);
            return load;
        }
    }

    /// <summary>Makes sure the files are on disk (downloading them the first time) without loading the model into memory.</summary>
    public async Task EnsureDownloadedAsync(Language language, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var pack = _packs(language);
        var total = Math.Max(1, pack.Files.Sum(f => f.Size));
        long done = 0;
        foreach (var spec in pack.Files)
        {
            var before = done;
            var size = spec.Size;
            var filePart = new DelegateProgress(p => progress?.Report(Math.Min(1.0, (before + p * size) / total)));
            await _models.EnsureAsync(spec, _modelDir, filePart, ct);
            done += spec.Size;
        }
        progress?.Report(1.0);
    }

    /// <summary>Whether the recogniser is in memory right now.</summary>
    public bool IsReady(Language language)
    {
        lock (_gate) return _loads.TryGetValue(language, out var t) && t.IsCompletedSuccessfully;
    }

    /// <summary>
    /// The recogniser for a language that was loaded before. It stays valid across unloads: if the real one was released it is
    /// loaded again (a few seconds) when it is used. Throws when the language was never loaded.
    /// </summary>
    public IAsr Get(Language language)
    {
        lock (_gate)
        {
            if (_handles.TryGetValue(language, out var handle)) return handle;
            if (_loads.TryGetValue(language, out var t) && t.IsCompletedSuccessfully)
                return _handles[language] = new ManagedAsr(this, language);
        }
        throw new InvalidOperationException($"{Languages.DisplayName(language)} is not loaded yet.");
    }

    /// <summary>Releases every recogniser that has not been used for <paramref name="idleFor"/> and is not recognising right now.</summary>
    /// <returns>How many were released.</returns>
    public int UnloadIdle(TimeSpan idleFor)
    {
        var released = new List<IAsr>();
        lock (_gate)
        {
            var now = Environment.TickCount64;
            foreach (var (language, load) in _loads.ToList())
            {
                if (!load.IsCompletedSuccessfully) continue;
                if (_busy.GetValueOrDefault(language) > 0) continue;
                if (now - _lastUse.GetValueOrDefault(language) < idleFor.TotalMilliseconds) continue;
                released.Add(load.Result);
                _handles.TryAdd(language, new ManagedAsr(this, language)); // Get must keep working for a language that was loaded once
                _loads.Remove(language);
            }
        }
        foreach (var engine in released) engine.Dispose();
        if (released.Count > 0) Unloaded?.Invoke();
        return released.Count;
    }

    /// <summary>
    /// Forgets the recogniser of a language so the next use loads it again from whatever <c>packs</c> now says (the person switched
    /// to another model for it). Handles from <see cref="Get"/> stay valid. One that is recognising right now finishes first.
    /// </summary>
    public void Reset(Language language)
    {
        Task<IAsr>? load;
        lock (_gate)
        {
            _loads.Remove(language, out load);
            _lastUse.Remove(language);
        }
        if (load == null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var engine = await load.ConfigureAwait(false);
                while (true)
                {
                    lock (_gate) if (_busy.GetValueOrDefault(language) == 0) break;
                    await Task.Delay(50).ConfigureAwait(false);
                }
                engine.Dispose();
                Unloaded?.Invoke();
            }
            catch (Exception) { /* it never loaded: nothing to release */ }
        });
    }

    private void Touch(Language language) => _lastUse[language] = Environment.TickCount64;

    private string Run(Language language, float[] pcm16k)
    {
        while (true)
        {
            IAsr? engine = null;
            lock (_gate)
            {
                if (_loads.TryGetValue(language, out var t) && t.IsCompletedSuccessfully)
                {
                    engine = t.Result;
                    _busy[language] = _busy.GetValueOrDefault(language) + 1; // the engine cannot be released while this is above zero
                    Touch(language);
                }
            }
            if (engine == null)
            {
                EnsureReadyAsync(language).GetAwaiter().GetResult(); // released while idle: load it again, then go round once more
                continue;
            }
            try { return engine.Transcribe(pcm16k); }
            finally
            {
                lock (_gate)
                {
                    _busy[language]--;
                    Touch(language);
                }
            }
        }
    }

    private async Task<IAsr> LoadAsync(Language language, IProgress<double>? progress, CancellationToken ct)
    {
        var pack = _packs(language);
        await EnsureDownloadedAsync(language, progress, ct);
        return await Task.Run(() =>
        {
            var engine = pack.Create(_modelDir);
            // The first run of a freshly loaded model is several times slower than the rest; do it now on silence.
            engine.Transcribe(new float[16000]);
            return engine;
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
            foreach (var t in _loads.Values)
                if (t.IsCompletedSuccessfully) t.Result.Dispose();
            _loads.Clear();
            _handles.Clear();
        }
    }

    /// <summary>The stable face of one language's recogniser: it finds the live engine (or loads it again) on every call.</summary>
    private sealed class ManagedAsr(EngineManager owner, Language language) : IAsr
    {
        public string Transcribe(float[] pcm16k) => owner.Run(language, pcm16k);
        public void Dispose() { } // the manager owns the real engine
    }

    private sealed class DelegateProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
