using System.IO;
using System.Threading.Channels;
using System.Windows;
using VoiceWeave.Core;
using VoiceWeave.Engine;
using VoiceWeave.Win;
using CoreDictionary = VoiceWeave.Core.Dictionary;

namespace VoiceWeave.App;

public partial class App : Application
{
    private const string DefaultDictionary =
        "# Words the speech recogniser often gets wrong.  Format:  what it hears => what you want\n" +
        "# Exact phrases are replaced; close misspellings of the right-hand side are fixed automatically.\n" +
        "# Example:\n" +
        "#   quark us => Quarkus\n" +
        "#   argo cd => Argo CD\n";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private Settings _settings = new();
    private OverlayWindow _overlay = null!;
    private MainWindow? _main;
    private TrayIcon _tray = null!;
    private WaveInMic? _mic;
    private Recorder _recorder = null!;
    // The microphone is open only while dictating, unless the wake word needs it open all the time (_micStandby).
    private readonly object _micGate = new();
    private bool _micStandby;
    private Win32Clipboard? _clipboard;
    private KeyboardHook? _hook;
    private DictationController _controller = null!;
    private DictationPipeline? _pipeline;
    private EngineManager _engines = null!;
    private SpeechRouter _router = null!;
    private LanguageIdManager _lid = null!;
    private LlamaCleaner _cleaner = null!;
    private CorrectionLearner _learner = null!;
    private System.Net.Http.HttpClient? _http;
    private ModelManager? _models;
    private WakeWordService? _wake;
    private readonly SemaphoreSlim _wakeGate = new(1, 1);
    private readonly SilenceEnder _ender = new();
    private volatile bool _wakeSession; // the dictation in progress began with the wake phrase, so nobody is holding a key
    private FileSystemWatcher? _watcher;
    private readonly StartupRegistration _startup = new();
    private readonly CancellationTokenSource _exit = new();

    // ---- what the window sees ------------------------------------------------------------------------------------

    public Settings Settings => _settings;
    public HistoryStore? History { get; private set; }
    public string StatusText { get; private set; } = "Starting…";
    /// <summary>What the wake word is doing: downloading, listening for a phrase, or why it is off.</summary>
    public string WakeWordStatus { get; private set; } = "";
    public SpeechMode Mode => _router.Mode;
    public bool StartupEnabled => _startup.IsEnabled();

    /// <summary>A newer release found on GitHub, or null.</summary>
    public UpdateInfo? Update { get; private set; }
    /// <summary>What the update area should say: checking, up to date, downloading 42%, failed…</summary>
    public string UpdateStatus { get; private set; } = "";
    public bool UpdateBusy { get; private set; }
    public static Version CurrentVersion { get; } = typeof(App).Assembly.GetName().Version ?? new Version(0, 0);
    /// <summary>An unversioned build from source (1.0.0.0) never offers updates.</summary>
    public static bool IsDevelopmentBuild => CurrentVersion == new Version(1, 0, 0, 0);

    /// <summary>The status line changed (loading, downloading, ready…).</summary>
    public event Action? StatusChanged;
    /// <summary>A setting changed from the tray or the window, so every view should refresh.</summary>
    public event Action? SettingsChanged;
    /// <summary>The update state (found, checking, downloading, failed) changed.</summary>
    public event Action? UpdateChanged;
    /// <summary>A dictation finished and was added to the history (if history is on).</summary>
    public event Action<HistoryEntry>? Dictated;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _mutex = new Mutex(true, @"Local\VoiceWeave.SingleInstance", out var first);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\VoiceWeave.Show");
        if (!first)
        {
            _showEvent.Set(); // ask the running copy to show itself
            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) => DiagLog.Write("CRASH: " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) => DiagLog.Write("background error: " + args.Exception.GetBaseException());
        DispatcherUnhandledException += (_, args) =>
        {
            DiagLog.Write("UI error: " + args.Exception);
            _overlay?.ShowToast("Something went wrong: " + args.Exception.Message, 5000);
            args.Handled = true;
        };

        _settings = Settings.Load();
        AppPaths.ModelsFolderSetting = _settings.ModelsFolder;
        Directory.CreateDirectory(AppPaths.Root);
        DiagLog.Write($"started v{typeof(App).Assembly.GetName().Version}; language={_settings.Language} roman={_settings.RomanOutput}; models={AppPaths.Models}");
        if (!File.Exists(AppPaths.Dictionary)) File.WriteAllText(AppPaths.Dictionary, DefaultDictionary);
        ApplyHistorySettings();

        _overlay = new OverlayWindow(_settings);
        _overlay.Show();
        if (!_settings.BarVisible) _overlay.Hide();

        _tray = new TrayIcon(_settings.BarVisible, _startup.IsEnabled(), SpeechModes.Parse(_settings.Language), _settings.RomanOutput, _settings.LearnCorrections);
        WireTray();

        InitEngines();
        StartAudioAndController();
        _ = ApplyWakeWordAsync();
        if (_settings.CleanupModel && _settings.FasterCleanup) _ = ApplyFasterCleanupAsync(loadNow: _settings.KeepModelsLoaded);
        WireOverlay();
        StartHotkey();
        WatchDictionary();
        WatchForSecondLaunch();
        StartUpdateLoop();

        // Started by hand: show the window. Started at sign-in (--background) it stays in the tray, except the very first time.
        var background = e.Args.Contains("--background");
        if (!background || !_settings.WelcomeDismissed) ShowMainWindow();
    }

    // ---- the window ----------------------------------------------------------------------------------------------

    public void ShowMainWindow()
    {
        _main ??= new MainWindow(this);
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    /// <summary>The window was closed with the X: the app keeps running in the tray. Say so once.</summary>
    internal void MainWindowHidden()
    {
        MemoryTrim.Soon();
        if (_settings.TrayHintShown) return;
        _settings.TrayHintShown = true;
        _settings.Save();
        _tray.ShowBalloon("VoiceWeave is still running", "Hold Ctrl+Win to dictate. Open the window again from the tray icon.");
    }

    public void QuitApp() => Dispatcher.BeginInvoke(() => Shutdown());

    // ---- settings, shared by the tray and the window ---------------------------------------------------------------

    public void ChangeMode(SpeechMode mode)
    {
        if (mode == _router.Mode) return;
        DiagLog.Write("language selected: " + mode);
        _settings.Language = SpeechModes.Code(mode);
        _settings.Save();
        _router.Mode = mode;
        _tray.SetLanguageChecked(mode);
        SettingsChanged?.Invoke();
        _ = PrepareModeAsync(mode);
    }

    public void SetRoman(bool on)
    {
        _settings.RomanOutput = on;
        _settings.Save();
        _tray.SetRomanChecked(on);
        SettingsChanged?.Invoke();
    }

    public void SetLearn(bool on)
    {
        _settings.LearnCorrections = on;
        _settings.Save();
        _learner.Enabled = on;
        if (!on) _learner.Cancel();
        _tray.SetLearnChecked(on);
        SettingsChanged?.Invoke();
    }

    public void SetWakeWord(bool on)
    {
        _settings.WakeWordEnabled = on;
        _settings.Save();
        SettingsChanged?.Invoke();
        _ = ApplyWakeWordAsync();
    }

    public void SetWakeWordCloseOnly(bool on)
    {
        _settings.WakeWordCloseOnly = on;
        _settings.Save();
        if (_wake != null) _wake.MinLevel = on ? _settings.WakeWordMinLevel : 0f;
        SettingsChanged?.Invoke();
    }

    /// <returns>Null when the phrase was accepted, otherwise what is wrong with it.</returns>
    public string? SetWakeWordPhrase(string phrase)
    {
        phrase = string.Join(' ', phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (WakeWordTokenizer.Words(phrase) == null) return "Use one to six plain English words, letters only.";
        if (phrase.Length < 6) return "That is too short, it would start by mistake. Try something like \"hey voice\".";
        _settings.WakeWordPhrase = phrase;
        _settings.Save();
        SettingsChanged?.Invoke();
        if (_wake != null)
        {
            try { _wake.Spotter.SetPhrase(phrase); SetWakeStatus($"Listening for \"{phrase}\""); }
            catch (ArgumentException e) { return e.Message; }
        }
        return null;
    }

    private void SetWakeStatus(string text)
    {
        WakeWordStatus = text;
        DiagLog.Write("wake word: " + text);
        Dispatcher.BeginInvoke(() => SettingsChanged?.Invoke());
    }

    private void StopWakeWord()
    {
        var service = _wake;
        _wake = null;
        if (service == null) return;
        if (_mic != null) _mic.Samples -= service.Feed;
        service.Dispose();
    }

    /// <summary>Starts or stops listening for the wake phrase to match the setting, downloading its small model the first time.</summary>
    private async Task ApplyWakeWordAsync()
    {
        await _wakeGate.WaitAsync();
        try
        {
            StopWakeWord();
            if (!_settings.WakeWordEnabled) { StandbyMic(false); SetWakeStatus(""); return; }
            if (_mic == null || _models == null) { SetWakeStatus("No microphone available"); return; }

            var progress = new Progress<double>(p => { if (p is > 0 and < 1) SetWakeStatus($"Downloading the wake word model: {p:P0}"); });
            await WakeWordModel.EnsureAsync(_models, AppPaths.Models, progress, _exit.Token);

            var dir = Path.Combine(AppPaths.Models, WakeWordModel.Folder);
            var spotter = await Task.Run(() => new WakeWordSpotter(dir, _settings.WakeWordPhrase, _settings.WakeWordBoost, _settings.WakeWordThreshold));
            var service = new WakeWordService(spotter) { Paused = () => _controller.State != DictationState.Idle };
            service.MinLevel = _settings.WakeWordCloseOnly ? _settings.WakeWordMinLevel : 0f;
            service.Heard += OnWakeWordHeard;
            service.TooQuiet += OnWakeWordTooQuiet;
            _wake = service;
            _mic.Samples += service.Feed;
            if (!StandbyMic(true)) throw new InvalidOperationException("the microphone could not be opened");
            SetWakeStatus($"Listening for \"{_settings.WakeWordPhrase}\"");
            _ = Task.Run(() => LogWakeWordLoadAsync(service));
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            StopWakeWord();
            StandbyMic(false);
            SetWakeStatus("The wake word is unavailable: " + e.Message);
        }
        finally { _wakeGate.Release(); }
    }

    /// <summary>For the diagnostic log: how much processor the listening takes, so a slow machine can be spotted.</summary>
    private async Task LogWakeWordLoadAsync(WakeWordService service)
    {
        try
        {
            while (ReferenceEquals(_wake, service) && !_exit.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), _exit.Token);
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                DiagLog.Write($"wake word load: {service.CpuPerAudioSecond:P2} of one core while listening; app memory {self.WorkingSet64 / (1024 * 1024)} MB");
            }
        }
        catch (OperationCanceledException) { }
    }

    private long _quietNoticeAt;

    /// <summary>The phrase was heard but too quietly: say so in the window (so a quiet voice or mic is not a silent failure), then go back to "Listening".</summary>
    private void OnWakeWordTooQuiet(float level)
    {
        DiagLog.Write($"wake word ignored: too quiet (level {level:F3}, needs {_settings.WakeWordMinLevel:F3})");
        var service = _wake;
        if (service == null) return;
        var phrase = _settings.WakeWordPhrase;
        var stamp = Environment.TickCount64;
        _quietNoticeAt = stamp;
        SetWakeStatus($"Heard \"{phrase}\" but too quietly, so it was ignored. Speak closer or louder, or turn off \"Only respond to close, clear speech\".");
        _ = Task.Delay(8000).ContinueWith(_ =>
        {
            if (_quietNoticeAt == stamp && ReferenceEquals(_wake, service)) SetWakeStatus($"Listening for \"{_settings.WakeWordPhrase}\"");
        });
    }

    private void OnWakeWordHeard()
    {
        if (_controller.State != DictationState.Idle) return;
        DiagLog.Write("wake word heard");
        _ender.Start(Environment.TickCount64);
        _wakeSession = true;
        BeginDictation(latched: true, dropPreRoll: true);
    }

    /// <summary>Ends a dictation started by the wake phrase once the person stops talking (or never starts).</summary>
    private void OnWakeLevel(float rms)
    {
        if (!_wakeSession) return;
        switch (_ender.OnLevel(rms, Environment.TickCount64))
        {
            case EndAction.Finish:
                _wakeSession = false;
                _controller.Finish();
                break;
            case EndAction.Cancel:
                _wakeSession = false;
                _controller.Cancel();
                Dispatcher.BeginInvoke(() => _overlay.ShowToast("Didn't hear anything", 2500));
                break;
        }
    }

    public void SetBarVisible(bool on)
    {
        _settings.BarVisible = on;
        if (on) _overlay.Show(); else _overlay.Hide();
        _tray.SetBarChecked(on);
        _settings.Save();
        SettingsChanged?.Invoke();
    }

    public void SetStartup(bool on)
    {
        _startup.Set(on, Environment.ProcessPath!);
        _tray.SetStartupChecked(_startup.IsEnabled());
        SettingsChanged?.Invoke();
    }

    public void SetAutoUpdate(bool on)
    {
        _settings.AutoUpdate = on;
        _settings.Save();
        SettingsChanged?.Invoke();
    }

    public void SetKeepHistory(bool on)
    {
        _settings.KeepHistory = on;
        _settings.Save();
        SettingsChanged?.Invoke();
    }

    public void SetHistoryDays(int days)
    {
        _settings.HistoryDays = days;
        _settings.Save();
        ApplyHistorySettings();
        SettingsChanged?.Invoke();
    }

    public void DismissWelcome()
    {
        _settings.WelcomeDismissed = true;
        _settings.Save();
        SettingsChanged?.Invoke();
    }

    /// <summary>(Re)opens the history with the retention the user chose; older entries fall away.</summary>
    private void ApplyHistorySettings()
    {
        var retention = _settings.HistoryDays > 0 ? TimeSpan.FromDays(_settings.HistoryDays) : (TimeSpan?)null;
        History = new HistoryStore(AppPaths.History, 1000, retention, protect: ProtectLine, unprotect: UnprotectLine);
    }

    /// <summary>History lines are sealed with the signed-in Windows account's key (DPAPI): the file is not readable text, and not by other accounts.</summary>
    private static string ProtectLine(string line) => Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
        System.Text.Encoding.UTF8.GetBytes(line), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    private static string? UnprotectLine(string text)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromBase64String(text), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException) { return null; }
    }

    // ---- updates ---------------------------------------------------------------------------------------------------

    private static string UpdateFolder => Path.Combine(AppPaths.Root, "updates");

    private void SetUpdateState(string status, bool busy)
    {
        UpdateStatus = status;
        UpdateBusy = busy;
        UpdateChanged?.Invoke();
    }

    /// <summary>Checks GitHub shortly after start and then every six hours (if the user has not turned that off).</summary>
    private void StartUpdateLoop()
    {
        if (IsDevelopmentBuild) return;
        _ = Task.Run(async () =>
        {
            try
            {
                try { if (Directory.Exists(UpdateFolder)) Directory.Delete(UpdateFolder, true); } catch (IOException) { } // leftovers of an earlier update
                await Task.Delay(TimeSpan.FromSeconds(30), _exit.Token);
                while (!_exit.IsCancellationRequested)
                {
                    if (_settings.AutoUpdate) await Dispatcher.InvokeAsync(() => CheckForUpdateAsync(manual: false)).Task.Unwrap();
                    await Task.Delay(TimeSpan.FromHours(6), _exit.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>Asks GitHub whether a newer version exists. A manual check says so when there is none; an automatic one stays quiet.</summary>
    public async Task CheckForUpdateAsync(bool manual)
    {
        if (UpdateBusy) return;
        if (IsDevelopmentBuild)
        {
            if (manual) SetUpdateState("This is a development build, so it does not check for updates.", false);
            return;
        }
        SetUpdateState("Checking for updates…", true);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_exit.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var http = new System.Net.Http.HttpClient();
            var found = await new UpdateChecker(http).CheckAsync(CurrentVersion, timeout.Token);
            var isNew = found != null && found.Version != Update?.Version;
            Update = found;
            SetUpdateState(found != null ? $"Version {found.Version} is available." : manual ? "You are up to date." : "", false);
            if (found != null) DiagLog.Write($"update available: {found.Version}");
            if (isNew && !manual) _tray.ShowBalloon("VoiceWeave update available", $"Version {found!.Version} is ready. Open VoiceWeave to install it.");
        }
        catch (Exception e) when (e is not OperationCanceledException || !_exit.IsCancellationRequested)
        {
            DiagLog.Write("update check failed: " + e.Message);
            SetUpdateState(manual ? "Could not check for updates. Try again later." : "", false);
        }
    }

    /// <summary>Downloads the update, checks it, starts the installer and closes this copy so the installer can replace the files.</summary>
    public async Task InstallUpdateAsync()
    {
        var info = Update;
        if (info == null || UpdateBusy) return;
        SetUpdateState("Downloading 0%", true);
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var progress = new Progress<double>(p => SetUpdateState($"Downloading {p:P0}", true));
            var installer = await new UpdateChecker(http).DownloadAsync(info, UpdateFolder, progress, _exit.Token);
            SetUpdateState("Installing…", true);
            DiagLog.Write($"starting installer for {info.Version}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installer, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS")
            {
                UseShellExecute = true,
            });
            Shutdown(); // the installer starts the new version when it is done
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            DiagLog.Write("update failed: " + e.Message);
            SetUpdateState("The update could not be installed: " + e.Message, false);
        }
    }

    // ---- models and pipeline -------------------------------------------------------------------------------------

    private void InitEngines()
    {
        _http = new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var models = _models = new ModelManager(_http);
        _engines = new EngineManager(models, AppPaths.Models, language => LanguagePacks.For(language, _settings.FastSpeech, _settings.CleanupModel));
        _lid = new LanguageIdManager(models, AppPaths.Models, WhisperLanguageId.Files, dir => new WhisperLanguageId(dir));
        var mode = SpeechModes.Parse(_settings.Language);
        _router = new SpeechRouter(_engines.Get, () => _lid.Current, mode)
        {
            Trace = line => DiagLog.Write("segment: " + line),
            KnownTerms = KnownTermsCached,
        };
        _cleaner = new LlamaCleaner(AppPaths.Models);
        ApplyMemorySettings();
        _engines.Unloaded += MemoryTrim.Soon;
        _lid.Unloaded += MemoryTrim.Soon;
        _cleaner.Unloaded += MemoryTrim.Soon;
        _pipeline = new DictationPipeline(_router, new CleanupService(_cleaner) { UseVocabulary = () => _settings.VocabularyCleanup, UseModel = () => _settings.CleanupModel }, LoadDictionary())
        {
            RomanOutput = () => _settings.RomanOutput,
        };
        _ = PrepareModeAsync(mode);
    }

    private CoreDictionary? _knownFor;
    private IReadOnlySet<string> _known = new HashSet<string>();

    /// <summary>The dictionary's terms as a set, rebuilt only when the dictionary itself was replaced (this is asked for every sentence).</summary>
    private IReadOnlySet<string> KnownTermsCached()
    {
        var dictionary = _pipeline!.Dictionary;
        if (!ReferenceEquals(dictionary, _knownFor))
        {
            _known = dictionary.Terms.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _knownFor = dictionary;
        }
        return _known;
    }

    /// <summary>Models sit in memory only while they are being used, unless the user asked to keep them loaded for an instant start.</summary>
    private void ApplyMemorySettings()
    {
        // A cold start costs ~10 s (speech models) plus ~6 s (cleanup), so after a pause of a few minutes the next sentence felt stuck. Thirty idle minutes covers a normal working break.
        var idle = _settings.KeepModelsLoaded ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(30);
        _engines.IdleUnload = idle;
        _lid.IdleUnload = idle;
        _cleaner.IdleUnload = idle;
    }

    public void SetKeepModelsLoaded(bool on)
    {
        _settings.KeepModelsLoaded = on;
        _settings.Save();
        ApplyMemorySettings();
        SettingsChanged?.Invoke();
        if (on) _ = PrepareModeAsync(SpeechModes.Parse(_settings.Language)); // load them now rather than at the next dictation
        else MemoryTrim.Soon();
    }

    /// <summary>Makes sure the files of a mode are on disk, without loading any of them into memory.</summary>
    private async Task DownloadModeAsync(SpeechMode mode, IProgress<double>? progress = null)
    {
        foreach (var language in SpeechModes.Needs(mode)) await _engines.EnsureDownloadedAsync(language, progress, _exit.Token);
        if (SpeechModes.IsAuto(mode)) await _lid.EnsureDownloadedAsync(progress, _exit.Token);
    }

    /// <summary>A dictation is starting: load what it needs (the cleanup model in the background, so recognition is not held up by it).</summary>
    private Task ReadyForDictationAsync(SpeechMode mode)
    {
        if (SpeechModes.Needs(mode).Contains(Language.English)) _ = Task.Run(WarmCleanup);
        return EnsureModeAsync(mode);
    }

    /// <summary>Loads everything a speech mode needs: each language's recogniser, plus language detection for the auto modes.</summary>
    private async Task EnsureModeAsync(SpeechMode mode, IProgress<double>? progress = null)
    {
        foreach (var language in SpeechModes.Needs(mode)) await _engines.EnsureReadyAsync(language, progress, _exit.Token);
        if (SpeechModes.IsAuto(mode)) await _lid.EnsureReadyAsync(progress, _exit.Token);
    }

    /// <summary>Downloads (first time only) and loads a mode's models, telling the user how it is going.</summary>
    private async Task PrepareModeAsync(SpeechMode mode)
    {
        var name = SpeechModes.DisplayName(mode);
        try
        {
            var progress = new Progress<double>(p => { if (p is > 0 and < 1) Status($"{name}: downloading {p:P0}", toast: true); });
            if (_settings.KeepModelsLoaded)
            {
                var loaded = SpeechModes.Needs(mode).All(_engines.IsReady) && (!SpeechModes.IsAuto(mode) || _lid.Current != null);
                if (!loaded) Status($"Loading {name}…", toast: true);
                await EnsureModeAsync(mode, progress);
                if (SpeechModes.Needs(mode).Contains(Language.English)) _ = Task.Run(WarmCleanup);
            }
            else
            {
                // Only make sure the files are there. The models load when a dictation starts and are released when idle.
                await DownloadModeAsync(mode, progress);
            }
            Status(mode == SpeechMode.English ? "Ready: hold Ctrl+Win to dictate" : $"{name} ready: hold Ctrl+Win to dictate", toast: true);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Status($"Could not load {name}: {e.Message}", toast: true);
        }
    }

    /// <summary>Loads the cleanup model now (a few seconds) so the first sentence that needs it is not delayed.</summary>
    private void WarmCleanup()
    {
        if (!_settings.CleanupModel) return;
        try { _cleaner.Warm(); DiagLog.Write("cleanup model loaded"); }
        catch (Exception e) { DiagLog.Write("cleanup warm-up failed: " + e.Message); }
    }

    private CoreDictionary LoadDictionary() => TryLoadDictionary() ?? CoreDictionary.Parse("", _settings.SoundAlikeMatching);

    /// <summary>The dictionary file as it is now, or null when it cannot be read this moment (an editor holds it): callers keep what they have.</summary>
    private CoreDictionary? TryLoadDictionary()
    {
        try { return CoreDictionary.Parse(File.ReadAllText(AppPaths.Dictionary), _settings.SoundAlikeMatching); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Swaps in the edited dictionary, trying again for a moment if the file is still locked. A failed read never empties the dictionary.</summary>
    private async Task ReloadDictionaryAsync()
    {
        for (var attempt = 0; attempt < 5 && !_exit.IsCancellationRequested; attempt++)
        {
            if (TryLoadDictionary() is { } loaded && _pipeline != null) { _pipeline.Dictionary = loaded; return; }
            await Task.Delay(200);
        }
        DiagLog.Write("dictionary: could not be read after an edit; keeping the previous rules");
    }

    /// <summary>How casual this dictation should read: from the program in front when that setting is on, otherwise casual.</summary>
    private Tone ToneNow()
    {
        if (!_settings.ToneByApp) return Tone.Casual;
        var tone = ToneByApp.For(ForegroundApp.ProcessName());
        DiagLog.Write("tone by app: " + tone);
        return tone;
    }

    /// <summary>Switches the English recogniser between the standard model and the small quick one (downloaded the first time).</summary>
    public void SetFastSpeech(bool on)
    {
        _settings.FastSpeech = on;
        _settings.Save();
        DiagLog.Write("fast speech: " + (on ? "on" : "off"));
        SettingsChanged?.Invoke();
        _engines.Reset(Language.English);
        _ = PrepareModeAsync(SpeechModes.Parse(_settings.Language)); // fetch the files (and load them if models are kept loaded) now, not at the next dictation
    }

    public void SetMicDevice(string name)
    {
        _settings.MicDevice = name;
        _settings.Save();
        DiagLog.Write("microphone: " + (name.Length == 0 ? "Windows default" : name));
        lock (_micGate)
        {
            _mic.DeviceName = name;
            // Open all the time (wake word on): reopen on the new device. Otherwise it is picked up when the next dictation opens it.
            if (_micStandby && _controller.State != DictationState.Recording)
            {
                try { _mic.Stop(); _mic.Start(); }
                catch (Exception e) { DiagLog.Write("microphone: " + e.Message); }
            }
        }
        SettingsChanged?.Invoke();
    }

    public void SetCleanupModel(bool on)
    {
        _settings.CleanupModel = on;
        _settings.Save();
        DiagLog.Write("cleanup model: " + (on ? "on" : "off"));
        SettingsChanged?.Invoke();
        if (!on) _cleaner.Unload();
        _engines.Reset(Language.English); // the English pack gains or loses the cleanup file
        _ = PrepareModeAsync(SpeechModes.Parse(_settings.Language));
        if (on && _settings.FasterCleanup) _ = ApplyFasterCleanupAsync(loadNow: true);
    }

    public string FasterCleanupStatus { get; private set; } = "";
    private readonly SemaphoreSlim _fasterGate = new(1, 1);

    public void SetFasterCleanup(bool on)
    {
        _settings.FasterCleanup = on;
        _settings.Save();
        SettingsChanged?.Invoke();
        _ = ApplyFasterCleanupAsync(loadNow: true);
    }

    private void SetFasterStatus(string text)
    {
        FasterCleanupStatus = text;
        DiagLog.Write("faster cleanup: " + (text.Length == 0 ? "off" : text));
        Dispatcher.BeginInvoke(() => SettingsChanged?.Invoke());
    }

    /// <summary>Switches the cleanup model to the smaller copy (making it first if needed) or back to the standard one, and falls back if it will not load.</summary>
    private async Task ApplyFasterCleanupAsync(bool loadNow)
    {
        await _fasterGate.WaitAsync();
        var standard = Path.Combine(AppPaths.Models, LlamaCleaner.File.Name);
        try
        {
            if (!_settings.CleanupModel) { SetFasterStatus(""); return; }
            if (!_settings.FasterCleanup) { _cleaner.UseModel(standard); SetFasterStatus(""); return; }
            if (_models == null) return;
            if (!FasterCleanupModel.IsReady(AppPaths.Models))
            {
                SetFasterStatus("Preparing the faster cleanup model. This happens once and takes about a minute.");
                await _models.EnsureAsync(LlamaCleaner.File, AppPaths.Models, null, _exit.Token); // already there after the first English dictation
                await FasterCleanupModel.EnsureAsync(AppPaths.Models, _exit.Token);
            }
            _cleaner.UseModel(FasterCleanupModel.Path(AppPaths.Models));
            // Loading it now means a damaged file fails here, not mid-dictation. At start-up it waits for the first dictation instead.
            if (loadNow) await Task.Run(() => { _cleaner.Warm(); if (!_settings.KeepModelsLoaded) _cleaner.Unload(); }, _exit.Token);
            SetFasterStatus("Faster cleanup is on");
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            _cleaner.UseModel(standard);
            _settings.FasterCleanup = false;
            _settings.Save();
            SetFasterStatus("Faster cleanup is not available: " + e.Message);
        }
        finally { _fasterGate.Release(); }
    }

    public void SetToneByApp(bool on)
    {
        _settings.ToneByApp = on;
        _settings.Save();
        SettingsChanged?.Invoke();
    }

    public void SetVocabularyCleanup(bool on)
    {
        _settings.VocabularyCleanup = on;
        _settings.Save();
        SettingsChanged?.Invoke();
    }

    public void SetSoundAlike(bool on)
    {
        _settings.SoundAlikeMatching = on;
        _settings.Save();
        if (_pipeline != null && TryLoadDictionary() is { } reloaded) _pipeline.Dictionary = reloaded;
        SettingsChanged?.Invoke();
    }

    private void WatchDictionary()
    {
        _watcher = new FileSystemWatcher(AppPaths.Root, Path.GetFileName(AppPaths.Dictionary)) { EnableRaisingEvents = true };
        var edits = 0;
        _watcher.Changed += async (_, _) =>
        {
            // Editors write in several steps and each one raises an event: only the last of a burst reloads.
            var mine = Interlocked.Increment(ref edits);
            try
            {
                await Task.Delay(300);
                if (mine == Volatile.Read(ref edits)) await ReloadDictionaryAsync();
            }
            catch (Exception e) { DiagLog.Write("dictionary reload failed: " + e.Message); } // async void: nothing may escape
        };
    }

    // ---- audio, controller ---------------------------------------------------------------------------------------

    /// <summary>Opens the microphone (if closed) and starts a dictation, as one step so it is not closed in between.</summary>
    private void BeginDictation(bool latched, bool dropPreRoll = false)
    {
        lock (_micGate)
        {
            try { _recorder.Arm(); }
            catch (Exception e)
            {
                Status("No microphone available: " + e.Message, toast: true);
                return;
            }
            _controller.Begin(latched, dropPreRoll);
        }
    }

    /// <summary>Keeps the microphone open between dictations (wake word on) or lets it close when idle. False if it could not be opened.</summary>
    private bool StandbyMic(bool on)
    {
        lock (_micGate)
        {
            _micStandby = on;
            if (on)
            {
                try { _recorder.Arm(); }
                catch (Exception e) { _micStandby = false; DiagLog.Write("microphone: " + e.Message); return false; }
                return true;
            }
        }
        ReleaseMicIfIdle();
        return true;
    }

    /// <summary>Closes the microphone once nothing is recording, unless the wake word is listening through it.</summary>
    private void ReleaseMicIfIdle()
    {
        lock (_micGate)
        {
            if (_micStandby || _controller.State == DictationState.Recording) return;
            _recorder.Disarm();
        }
    }

    private void StartAudioAndController()
    {
        _mic = new WaveInMic { DeviceName = _settings.MicDevice };
        var recorder = _recorder = new Recorder(_mic, new PreRoll(16000, 500), keepAudio: false);
        // No Arm() here: the microphone stays closed until a dictation starts or the wake word is switched on.
        _clipboard = new Win32Clipboard(_overlay.Handle);
        // Each dictation gets a session that recognises sentences while you are still speaking.
        _controller = new DictationController(recorder,
            () => _pipeline!.StartSession(ToneNow(), () => ReadyForDictationAsync(SpeechModes.Parse(_settings.Language))),
            _clipboard, new SendInputPaster(), FocusProbe.Get, TimeSpan.FromMilliseconds(150));

        // Self-learning: after a paste, watch that stretch of the text box and turn the user's fixes into dictionary rules.
        _learner = new CorrectionLearner(UiaFieldText.CaptureFocused, new DictionaryFileStore(), LearnerTiming.Default)
        {
            Enabled = _settings.LearnCorrections,
            Trace = line => DiagLog.Write("learning " + line),
        };
        _learner.Learned += message =>
        {
            DiagLog.Write("learned a correction");
            Dispatcher.BeginInvoke(() =>
            {
                const string prefix = "Remembered: ";
                _overlay.ShowLearned(message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message);
                _tray.SetUndoEnabled(_learner.CanUndo);
            });
        };
        _controller.Pasted += (result, _) => _learner.Watch(result.Final, result.Rules);
        _controller.StateChanged += state => { if (state == DictationState.Recording) _learner.Cancel(); };
        _controller.StateChanged += state => { if (state != DictationState.Recording) _wakeSession = false; };
        _controller.StateChanged += state => { if (state != DictationState.Recording) _ = Task.Run(ReleaseMicIfIdle); };
        _controller.Level += OnWakeLevel;

        // History: every dictation that produced text, except text meant for a password box.
        _controller.Finished += (result, outcome, total) =>
        {
            if (outcome == InsertOutcome.SkippedPasswordField) return;
            var entry = new HistoryEntry(Guid.NewGuid(), DateTimeOffset.Now, result.Final, SpeechModes.Code(_router.Mode), total.TotalSeconds);
            if (_settings.KeepHistory) History?.Add(entry);
            Dispatcher.BeginInvoke(() => Dictated?.Invoke(entry));
        };

        _mic.Samples += _controller.PushLevel;
        _controller.Level += rms => Dispatcher.BeginInvoke(() => _overlay.PushLevel(rms));
        _controller.RegionalForced += () =>
        {
            var partner = SpeechModes.Partner(_router.Mode);
            if (partner == null) return;
            DiagLog.Write("regional language forced");
            Dispatcher.BeginInvoke(() => _overlay.ShowToast($"{Languages.DisplayName(partner.Value)} (Shift held)", 2000));
        };
        _controller.StateChanged += state => DiagLog.Write($"state: {state}");
        _controller.StateChanged += state => Dispatcher.BeginInvoke(() => _overlay.SetState(state, _controller.IsLatched));
        _controller.Message += text => DiagLog.Write("message: " + text);
        _controller.Message += text => Dispatcher.BeginInvoke(() => _overlay.ShowToast(text, 3500));
        _controller.Pasted += (r, total) => DiagLog.Write(
            $"pasted ({SpeechModes.Code(_router.Mode)}): {r.Final.Length} chars, total {total.TotalSeconds:F2}s (speech {r.AsrTime.TotalSeconds:F2}s, cleanup {r.CleanupTime.TotalSeconds:F2}s)");
        _controller.Pasted += (r, total) => Dispatcher.BeginInvoke(() =>
            _tray.SetStatus($"Last: {total.TotalSeconds:F1}s (speech {r.AsrTime.TotalSeconds:F1}s, cleanup {r.CleanupTime.TotalSeconds:F1}s)"));
    }

    // ---- floating bar and tray -----------------------------------------------------------------------------------

    private void WireOverlay()
    {
        _overlay.MenuRequested += () => _tray.ShowMenu();
        _overlay.HoldStarted += () => BeginDictation(latched: false);
        _overlay.HoldEnded += () => _controller.Finish();
        _overlay.Clicked += () =>
        {
            if (_controller.State == DictationState.Recording) _controller.Finish();
            else BeginDictation(latched: true);
        };
    }

    private void WireTray()
    {
        _tray.OpenWindow += () => Dispatcher.BeginInvoke(ShowMainWindow);
        _tray.ToggleBar += () => SetBarVisible(!_settings.BarVisible);
        _tray.ToggleStartup += () => SetStartup(!_startup.IsEnabled());
        _tray.LanguageSelected += ChangeMode;
        _tray.ToggleRoman += () => SetRoman(!_settings.RomanOutput);
        _tray.ToggleLearning += () => SetLearn(!_settings.LearnCorrections);
        _tray.UndoLearned += () =>
        {
            var undone = _learner.UndoLast();
            _tray.SetUndoEnabled(_learner.CanUndo);
            _overlay.ShowToast(undone ? "Removed the last learned corrections" : "Nothing to undo", 2500);
        };
        _tray.OpenDictionary += () => Dispatcher.BeginInvoke(() => { ShowMainWindow(); _main?.ShowPage("dictionary"); });
        _tray.OpenModels += () => { Directory.CreateDirectory(AppPaths.Models); Shell(AppPaths.Models); };
        _tray.Quit += QuitApp;
    }

    internal static void Shell(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void Status(string text, bool toast)
    {
        DiagLog.Write("status: " + text);
        Dispatcher.BeginInvoke(() =>
        {
            StatusText = text;
            _tray.SetStatus(text);
            StatusChanged?.Invoke();
            if (toast) _overlay.ShowToast(text, 3500);
        });
    }

    // ---- Ctrl+Win hotkey -----------------------------------------------------------------------------------------

    private void StartHotkey()
    {
        try { _hook = new KeyboardHook(); }
        catch (InvalidOperationException e)
        {
            Status("Hotkey unavailable: " + e.Message, toast: true);
            return;
        }
        // The hook thread only enqueues; the state machine and controller run on this worker, in order.
        var events = Channel.CreateUnbounded<(Core.KeyEvent ev, long t)>();
        _hook.KeyEvent += (ev, t) => events.Writer.TryWrite((ev, t));
        var machine = new HotkeyMachine(minHoldMs: 220, doubleTapMs: 450);
        _ = Task.Run(async () =>
        {
            await foreach (var (ev, t) in events.Reader.ReadAllAsync(_exit.Token))
            {
                // A dictation the wake phrase started has no key held: Esc cancels it and Ctrl+Win finishes it.
                if (_wakeSession && ev == Core.KeyEvent.EscDown) { _wakeSession = false; _controller.Cancel(); continue; }
                if (_wakeSession && ev == Core.KeyEvent.HoldDown) { _wakeSession = false; _controller.Finish(); continue; }
                var action = machine.On(ev, t);
                if (action != HotkeyAction.None) DiagLog.Write($"hotkey: {ev} -> {action}");
                switch (action)
                {
                    case HotkeyAction.StartRecording: BeginDictation(latched: false); break;
                    case HotkeyAction.StopAndTranscribe: _controller.Finish(); break;
                    case HotkeyAction.Cancel: _controller.Cancel(); break;
                    case HotkeyAction.ForceRegional: _controller.ForceRegional(); break;
                    case HotkeyAction.Learn:
                        _controller.Cancel(); // the chord had begun a recording
                        _ = Task.Run(() =>
                        {
                            var message = _learner.TeachSelection(UiaFieldText.ReadFocusedSelection());
                            Dispatcher.BeginInvoke(() => { if (!message.StartsWith("Remembered", StringComparison.Ordinal)) _overlay.ShowToast(message, 3500); });
                        });
                        break;
                    case HotkeyAction.Latch:
                        _controller.Latch();
                        await Dispatcher.BeginInvoke(() => _overlay.SetState(DictationState.Recording, latched: true));
                        break;
                }
            }
        });
    }

    // ---- second launch -------------------------------------------------------------------------------------------

    private RegisteredWaitHandle? _showWait;

    /// <summary>Shows the window when a second copy is started. The system wakes us for it: nothing polls.</summary>
    private void WatchForSecondLaunch()
    {
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent!, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            SetBarVisible(true);
            ShowMainWindow();
        }), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exit.Cancel();
        _showWait?.Unregister(null);
        _hook?.Dispose();
        _mic?.Dispose();
        _watcher?.Dispose();
        try { _controller?.Dispose(); } catch (AggregateException) { } // first: its worker may be inside a model
        StopWakeWord();
        _learner?.Dispose();
        _engines?.Dispose();
        _lid?.Dispose();
        _cleaner?.Dispose();
        _http?.Dispose();
        _tray?.Dispose();
        _clipboard?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
