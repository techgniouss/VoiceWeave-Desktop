using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VoiceWeave.Core;
using VoiceWeave.Engine;

namespace VoiceWeave.App;

/// <summary>One line of the history list as shown on screen.</summary>
public sealed record HistoryRow(Guid Id, string When, string Mode, string Text);

/// <summary>The VoiceWeave window: home and welcome, history, dictionary and settings. Closing it leaves dictation running in the tray.</summary>
public partial class MainWindow : Window
{
    private readonly App _app;
    private bool _loading;
    private bool _dictionaryDirty;

    public MainWindow(App app)
    {
        InitializeComponent();
        _app = app;

        foreach (var mode in SpeechModes.All) ModeBox.Items.Add(new ComboBoxItem { Content = SpeechModes.DisplayName(mode), Tag = mode });
        foreach (var (label, days) in new[] { ("7 days", 7), ("30 days", 30), ("90 days", 90), ("Never", 0) })
            RetentionBox.Items.Add(new ComboBoxItem { Content = label, Tag = days });

        AboutText.Text = $"VoiceWeave {VersionText()}. Free and open source (MIT licence). Speech recognition runs on this PC; nothing you say is sent anywhere.";

        _app.StatusChanged += () => Dispatcher.BeginInvoke(RefreshStatus);
        _app.SettingsChanged += () => Dispatcher.BeginInvoke(RefreshSettings);
        _app.UpdateChanged += () => Dispatcher.BeginInvoke(RefreshUpdate);
        _app.Dictated += OnDictated;
        if (_app.History != null) _app.History.Changed += OnHistoryChanged;

        RefreshStatus();
        RefreshSettings();
        RefreshUpdate();
        RefreshHistory();
    }

    // ---- navigation ------------------------------------------------------------------------------------------------

    public void ShowPage(string page)
    {
        switch (page)
        {
            case "history": NavHistory.IsChecked = true; break;
            case "dictionary": NavDictionary.IsChecked = true; break;
            case "settings": NavSettings.IsChecked = true; break;
            default: NavHome.IsChecked = true; break;
        }
    }

    private void OnNav(object sender, RoutedEventArgs e)
    {
        if (HomePage == null) return; // the first radio button is checked before the pages exist
        HomePage.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = NavHistory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DictionaryPage.Visibility = NavDictionary.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavHistory.IsChecked == true) RefreshHistory();
        if (NavDictionary.IsChecked == true && !_dictionaryDirty) LoadDictionary();
        if (NavSettings.IsChecked == true) RefreshSettings(); else StopMicTest();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The X hides the window; the app keeps listening for Ctrl+Win. "Quit VoiceWeave" really quits.
        e.Cancel = true;
        StopMicTest();
        Hide();
        _app.MainWindowHidden();
    }

    // ---- status and settings --------------------------------------------------------------------------------------------

    private void RefreshStatus()
    {
        var text = _app.StatusText;
        StatusText.Text = text;
        var failed = text.StartsWith("Could not", StringComparison.Ordinal) || text.Contains("unavailable") || text.StartsWith("No microphone", StringComparison.Ordinal);
        var ready = text.Contains("ready", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Ready", StringComparison.Ordinal) || text.StartsWith("Last:", StringComparison.Ordinal);
        StatusDot.Fill = (Brush)FindResource(failed ? "Danger" : ready ? "Teal" : "Gold");
    }

    private void RefreshSettings()
    {
        _loading = true;
        try
        {
            var s = _app.Settings;
            foreach (ComboBoxItem item in ModeBox.Items) if ((SpeechMode)item.Tag == _app.Mode) ModeBox.SelectedItem = item;
            RomanBox.IsChecked = s.RomanOutput;
            StartupBox.IsChecked = _app.StartupEnabled;
            BarBox.IsChecked = s.BarVisible;
            LearnBox.IsChecked = s.LearnCorrections;
            KeepHistoryBox.IsChecked = s.KeepHistory;
            AutoUpdateBox.IsChecked = s.AutoUpdate;
            SoundAlikeBox.IsChecked = s.SoundAlikeMatching;
            ToneAppBox.IsChecked = s.ToneByApp;
            VocabBox.IsChecked = s.VocabularyCleanup;
            FastSpeechBox.IsChecked = s.FastSpeech;
            try { RefreshMics(s.MicDevice); } catch (Exception e) { DiagLog.Write("microphone list: " + e.Message); }
            CleanupModelBox.IsChecked = s.CleanupModel;
            FasterBox.IsChecked = s.FasterCleanup;
            FasterBox.IsEnabled = s.CleanupModel;
            VocabBox.IsEnabled = s.CleanupModel;
            KeepLoadedBox.IsChecked = s.KeepModelsLoaded;
            FasterStatusText.Text = _app.FasterCleanupStatus;
            WakeBox.IsChecked = s.WakeWordEnabled;
            if (!WakePhraseBox.IsKeyboardFocusWithin) WakePhraseBox.Text = s.WakeWordPhrase;
            WakeStatusText.Text = _app.WakeWordStatus;
            WakeCloseBox.IsChecked = s.WakeWordCloseOnly;
            foreach (ComboBoxItem item in RetentionBox.Items) if ((int)item.Tag == s.HistoryDays) RetentionBox.SelectedItem = item;
            RetentionBox.IsEnabled = s.KeepHistory;
            ModelsPath.Text = AppPaths.Models;
            WelcomeCard.Visibility = s.WelcomeDismissed ? Visibility.Collapsed : Visibility.Visible;
            try { RefreshModels(s); } catch (Exception e) { DiagLog.Write("models card: " + e.Message); }
        }
        finally { _loading = false; }
    }

    // ---- models and options ---------------------------------------------------------------------------------------------

    private enum Need { Required, Optional, OnByDefault }

    /// <summary>One line of the "Models and options" card: what it is for, what it costs and where it stands right now.</summary>
    private sealed record ModelRow(string Name, Need Need, long Bytes, string What, string State, bool Good);

    private static string Size(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:F1} GB" : $"{Math.Max(1, (long)Math.Round(bytes / 1e6))} MB";

    private static bool Installed(IEnumerable<ModelSpec> files) =>
        files.All(f => File.Exists(Path.Combine(AppPaths.Models, f.Name)) && new FileInfo(Path.Combine(AppPaths.Models, f.Name)).Length == (f.InstalledSize ?? f.Size));

    private void RefreshModels(Settings s)
    {
        var mode = _app.Mode;
        var needs = SpeechModes.Needs(mode);
        var english = Parakeet.Files;
        var rows = new List<ModelRow>
        {
            new("Speech recognition", Need.Required, english.Sum(f => f.Size), "Turns your voice into text, on this PC. English; downloaded once on the first start.",
                s.FastSpeech ? "Installed, not in use" : Installed(english) ? "In use" : "Downloads on first start", Installed(english) && !s.FastSpeech),
            new("Text cleanup", Need.OnByDefault, LlamaCleaner.File.Size, "Removes fillers like 'you know' and settles 'no wait' corrections. Numbers, times, e-mail addresses, capitals and full stops are fixed without it, so you can switch it off in Settings.",
                !s.CleanupModel ? "Off, not downloaded" : File.Exists(Path.Combine(AppPaths.Models, LlamaCleaner.File.Name)) ? "In use" : "Downloads on first start", s.CleanupModel && File.Exists(Path.Combine(AppPaths.Models, LlamaCleaner.File.Name))),
            new("Faster cleanup copy", s.CleanupModel ? Need.OnByDefault : Need.Optional, 400_000_000, "A smaller copy of the cleanup model, about 30% quicker. Made on this PC from the model above (about a minute, once). Turn it off in Settings.",
                s.FasterCleanup ? (FasterCleanupModel.IsReady(AppPaths.Models) ? "On" : "Being prepared") : "Off", s.FasterCleanup && FasterCleanupModel.IsReady(AppPaths.Models)),
            new("Small, quick speech model", Need.Optional, Parakeet.FastFiles.Sum(f => f.Size), "About 2.7 times quicker and lighter, a little less accurate with noise and unusual names. Switch it on in Settings.",
                s.FastSpeech ? "On" : Installed(Parakeet.FastFiles) ? "Downloaded, off" : "Off, not downloaded", s.FastSpeech),
        };
        foreach (var (language, label) in new[] { (VoiceWeave.Engine.Language.Telugu, "Telugu"), (VoiceWeave.Engine.Language.Hindi, "Hindi"), (VoiceWeave.Engine.Language.Tamil, "Tamil") })
        {
            var files = LanguagePacks.For(language).Files;
            rows.Add(new ModelRow(label, Need.Optional, files.Sum(f => f.Size), $"Dictate in {label}. Choose it under Language above; it downloads then.",
                needs.Contains(language) ? "In use" : Installed(files) ? "Downloaded, not in use" : "Not downloaded", needs.Contains(language)));
        }
        rows.Add(new ModelRow("Language detection", Need.Optional, WhisperLanguageId.Files.Sum(f => f.Size), "Lets the 'English + Telugu / Hindi / Tamil' modes tell which language each sentence is in. Downloads with those modes.",
            SpeechModes.IsAuto(mode) ? "In use" : Installed(WhisperLanguageId.Files) ? "Downloaded, not in use" : "Not downloaded", SpeechModes.IsAuto(mode)));
        rows.Add(new ModelRow("Wake word", Need.Optional, 5_000_000, "Say \"hey voice\" to start dictating hands-free. Switch it on in Settings.",
            s.WakeWordEnabled ? "On" : WakeWordModel.IsInstalled(AppPaths.Models) ? "Downloaded, off" : "Off, not downloaded", s.WakeWordEnabled));

        var requiredTotal = english.Sum(f => f.Size) + (s.CleanupModel ? LlamaCleaner.File.Size : 0);
        ModelsIntro.Text = "One model is needed to dictate in English; the cleanup model is on by default and can be switched off. Everything marked Optional is downloaded only if you choose it; nothing leaves this PC except those downloads and update checks.";
        ModelsFooter.Text = $"Needed for English: {Size(requiredTotal)} of disk. Loaded models use roughly 1.5 GB of memory while you dictate and are released after 30 idle minutes (Settings can keep them loaded).";

        ModelsList.Children.Clear();
        foreach (var row in rows) ModelsList.Children.Add(BuildModelRow(row));
    }

    private UIElement BuildModelRow(ModelRow row)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 150 });

        var (badgeText, badgeBack, badgeFore) = row.Need switch
        {
            Need.Required => ("Required", (Brush)FindResource("Ink"), (Brush)Brushes.White),
            Need.OnByDefault => ("On by default", (Brush)FindResource("Gold"), (Brush)FindResource("Ink")),
            _ => ("Optional", (Brush)FindResource("Mint"), (Brush)FindResource("Ink")),
        };
        var badge = new Border
        {
            Background = badgeBack, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 2, 8, 3), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 1, 0, 0),
            Child = new TextBlock { Text = badgeText, Foreground = badgeFore, FontSize = 11.5, FontWeight = FontWeights.SemiBold },
        };
        Grid.SetColumn(badge, 0);

        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = row.Name, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = row.What, Style = (Style)FindResource("Subtle"), FontSize = 12.5 });
        Grid.SetColumn(text, 1);

        var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 0, 0, 0) };
        right.Children.Add(new TextBlock { Text = Size(row.Bytes), HorizontalAlignment = HorizontalAlignment.Right, FontWeight = FontWeights.SemiBold });
        right.Children.Add(new TextBlock { Text = row.State, HorizontalAlignment = HorizontalAlignment.Right, FontSize = 12.5, Foreground = row.Good ? (Brush)FindResource("Teal") : (Brush)FindResource("Muted") });
        Grid.SetColumn(right, 2);

        grid.Children.Add(badge);
        grid.Children.Add(text);
        grid.Children.Add(right);
        return grid;
    }

    private void RefreshUpdate()
    {
        var update = _app.Update;
        UpdateBanner.Visibility = update != null ? Visibility.Visible : Visibility.Collapsed;
        if (update != null)
        {
            UpdateTitle.Text = $"VoiceWeave {update.Version} is available";
            UpdateDetail.Text = _app.UpdateBusy ? _app.UpdateStatus : "Installs in a minute and reopens by itself. Your settings, models and history stay.";
        }
        UpdateInstall.IsEnabled = !_app.UpdateBusy;
        CheckNowButton.IsEnabled = !_app.UpdateBusy;
        UpdateStatusText.Text = _app.UpdateStatus;
    }

    private void OnInstallUpdate(object sender, RoutedEventArgs e) => _ = _app.InstallUpdateAsync();
    private void OnCheckNow(object sender, RoutedEventArgs e) => _ = _app.CheckForUpdateAsync(manual: true);
    private void OnAutoUpdateClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetAutoUpdate(AutoUpdateBox.IsChecked == true); }

    private void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ModeBox.SelectedItem is not ComboBoxItem { Tag: SpeechMode mode }) return;
        _app.ChangeMode(mode);
    }

    private void OnRomanClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetRoman(RomanBox.IsChecked == true); }
    private void OnStartupClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetStartup(StartupBox.IsChecked == true); }
    private void OnBarClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetBarVisible(BarBox.IsChecked == true); }
    private void OnToneAppClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetToneByApp(ToneAppBox.IsChecked == true); }
    private void OnKeepLoadedClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetKeepModelsLoaded(KeepLoadedBox.IsChecked == true); }
    private void OnFastSpeechClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetFastSpeech(FastSpeechBox.IsChecked == true); }
    // ---- microphone ------------------------------------------------------------------------------------------------------

    private VoiceWeave.Win.WaveInMic? _testMic;
    private System.Windows.Threading.DispatcherTimer? _testTimer;
    private float _testPeak, _testSmooth;
    private int _testTicks;

    private void RefreshMics(string chosen)
    {
        if (_testMic != null) return; // do not rebuild the list under a running test
        MicBox.Items.Clear();
        MicBox.Items.Add(new ComboBoxItem { Content = "Windows default", Tag = "" });
        var selected = 0;
        foreach (var name in VoiceWeave.Win.WaveInMic.DeviceNames())
        {
            if (MicBox.Items.Cast<ComboBoxItem>().Any(i => (string)i.Tag == name)) continue; // the list repeats names when two devices share one
            MicBox.Items.Add(new ComboBoxItem { Content = name, Tag = name });
            if (name == chosen) selected = MicBox.Items.Count - 1;
        }
        if (chosen.Length > 0 && selected == 0)
        {
            MicBox.Items.Add(new ComboBoxItem { Content = chosen + " (not connected, using the default)", Tag = chosen });
            selected = MicBox.Items.Count - 1;
        }
        MicBox.SelectedIndex = selected;
    }

    private void OnMicChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MicBox.SelectedItem is not ComboBoxItem { Tag: string name }) return;
        StopMicTest();
        _app.SetMicDevice(name);
    }

    private void OnMicTest(object sender, RoutedEventArgs e)
    {
        if (_testMic != null) { StopMicTest(); return; }
        try
        {
            var name = MicBox.SelectedItem is ComboBoxItem { Tag: string n } ? n : "";
            _testPeak = 0; _testSmooth = 0; _testTicks = 0;
            _testMic = new VoiceWeave.Win.WaveInMic { DeviceName = name };
            _testMic.Samples += OnTestSamples;
            _testMic.Start();
            _testTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _testTimer.Tick += (_, _) => UpdateMicTest();
            _testTimer.Start();
            MicTestButton.Content = "Stop test";
            MicTestText.Text = "Say a sentence in your normal voice.";
        }
        catch (Exception ex)
        {
            StopMicTest();
            MicTestText.Text = "Could not open that microphone: " + ex.Message;
        }
    }

    private void OnTestSamples(float[] samples)
    {
        double sum = 0;
        foreach (var v in samples) sum += v * v;
        var rms = (float)Math.Sqrt(sum / Math.Max(1, samples.Length));
        if (rms > _testSmooth) _testSmooth = rms; else _testSmooth = _testSmooth * 0.85f + rms * 0.15f;
        if (rms > _testPeak) _testPeak = rms;
    }

    private void UpdateMicTest()
    {
        var level = Math.Clamp((float)Math.Sqrt(_testSmooth / 0.25f), 0f, 1f);
        MicLevelBar.Width = 260 * level;
        if (++_testTicks >= 150) { StopMicTest(); return; } // about 12 seconds, so the microphone is not left open
        if (_testTicks % 12 != 0 || _testPeak == 0) return;
        MicTestText.Text = _testPeak switch
        {
            < 0.02f => "Barely hearing anything. Check that the right microphone is picked, it is not muted, and move closer.",
            < 0.06f => "Quiet. Move closer to the microphone or raise its volume in Windows sound settings.",
            > 0.7f => "Very loud and may distort. Move back a little or lower its volume in Windows sound settings.",
            _ => "Good level. Say it again at a normal distance, and check the bar stays low when you stop talking: a bar that keeps moving means noise in the room.",
        };
    }

    private void StopMicTest()
    {
        _testTimer?.Stop(); _testTimer = null;
        var mic = _testMic; _testMic = null;
        if (mic != null) { mic.Samples -= OnTestSamples; mic.Dispose(); }
        if (MicTestButton != null) MicTestButton.Content = "Test microphone";
        if (MicLevelBar != null) MicLevelBar.Width = 0;
    }

    private void OnCleanupModelClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetCleanupModel(CleanupModelBox.IsChecked == true); }
    private void OnFasterClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetFasterCleanup(FasterBox.IsChecked == true); }
    private void OnVocabClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetVocabularyCleanup(VocabBox.IsChecked == true); }
    private void OnSoundAlikeClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetSoundAlike(SoundAlikeBox.IsChecked == true); }
    private void OnWakeClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetWakeWord(WakeBox.IsChecked == true); }
    private void OnWakeCloseClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetWakeWordCloseOnly(WakeCloseBox.IsChecked == true); }
    private void OnSetWakePhrase(object sender, RoutedEventArgs e)
    {
        var problem = _app.SetWakeWordPhrase(WakePhraseBox.Text);
        if (problem != null) WakeStatusText.Text = problem;
    }
    private void OnLearnClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetLearn(LearnBox.IsChecked == true); }
    private void OnKeepHistoryClicked(object sender, RoutedEventArgs e) { if (!_loading) _app.SetKeepHistory(KeepHistoryBox.IsChecked == true); }
    private void OnRetentionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RetentionBox.SelectedItem is not ComboBoxItem { Tag: int days }) return;
        _app.SetHistoryDays(days);
        if (_app.History != null) _app.History.Changed += OnHistoryChanged; // a new store is opened with the new retention
        RefreshHistory();
    }

    private void OnSeeModels(object sender, RoutedEventArgs e) => ModelsCard.BringIntoView();
    private void OnOpenSettings(object sender, RoutedEventArgs e) => NavSettings.IsChecked = true;
    private void OnDismissWelcome(object sender, RoutedEventArgs e) => _app.DismissWelcome();
    private void OnQuit(object sender, RoutedEventArgs e) => _app.QuitApp();

    // ---- history -----------------------------------------------------------------------------------------------------

    private void OnDictated(HistoryEntry entry)
    {
        LastInfo.Text = $"Last dictation: {entry.Seconds:F1} s from release to text.";
    }

    private void OnHistoryChanged() => Dispatcher.BeginInvoke(RefreshHistory);

    private void RefreshHistory()
    {
        var store = _app.History;
        if (store == null || HistoryList == null) return;
        var entries = store.Search(SearchBox.Text);
        HistoryList.ItemsSource = entries.Select(ToRow).ToList();
        var total = store.All.Count;
        HistoryCount.Text = total == 0 ? "" : entries.Count == total ? $"{total} dictation{(total == 1 ? "" : "s")}" : $"{entries.Count} of {total}";
        ClearAll.IsEnabled = total > 0;

        var empty = entries.Count == 0;
        HistoryEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            var searching = SearchBox.Text.Trim().Length > 0 && total > 0;
            HistoryEmptyTitle.Text = searching ? "No matches" : "Nothing here yet";
            HistoryEmptyText.Text = searching ? "Try a different word." : _app.Settings.KeepHistory
                ? "Your dictations will appear here." : "History is turned off. Switch it on below to start keeping one.";
        }
    }

    private static HistoryRow ToRow(HistoryEntry e)
    {
        var local = e.When.ToLocalTime();
        var day = local.Date == DateTime.Today ? "Today" : local.Date == DateTime.Today.AddDays(-1) ? "Yesterday" : local.ToString("d MMM");
        return new HistoryRow(e.Id, $"{day}, {local:HH:mm}", SpeechModes.DisplayName(SpeechModes.Parse(e.Mode)), e.Text);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RefreshHistory();

    private void OnCopyEntry(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not Guid id) return;
        var entry = _app.History?.All.FirstOrDefault(x => x.Id == id);
        if (entry == null) return;
        try { Clipboard.SetText(entry.Text); ((Button)sender).Content = "Copied"; }
        catch (System.Runtime.InteropServices.COMException) { ((Button)sender).Content = "Try again"; } // another app holds the clipboard
    }

    private void OnDeleteEntry(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is Guid id) _app.History?.Delete(id);
    }

    private void OnClearHistory(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this, "Delete every saved dictation? This cannot be undone.", "Clear history",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) _app.History?.Clear();
    }

    // ---- dictionary --------------------------------------------------------------------------------------------------

    private void LoadDictionary()
    {
        try { DictionaryBox.Text = File.Exists(AppPaths.Dictionary) ? File.ReadAllText(AppPaths.Dictionary) : ""; }
        catch (IOException) { DictionaryBox.Text = ""; }
        _dictionaryDirty = false;
        DictionarySave.IsEnabled = DictionaryRevert.IsEnabled = false;
        DictionaryStatus.Text = "";
    }

    private void OnDictionaryEdited(object sender, TextChangedEventArgs e)
    {
        if (DictionarySave == null) return;
        // Loading the file also raises this event; only a real edit marks the text as changed.
        var onDisk = File.Exists(AppPaths.Dictionary) ? SafeRead(AppPaths.Dictionary) : "";
        _dictionaryDirty = DictionaryBox.Text != onDisk;
        DictionarySave.IsEnabled = DictionaryRevert.IsEnabled = _dictionaryDirty;
        DictionaryStatus.Text = _dictionaryDirty ? "Unsaved changes" : "";
    }

    private void OnSaveDictionary(object sender, RoutedEventArgs e)
    {
        try
        {
            File.WriteAllText(AppPaths.Dictionary, DictionaryBox.Text);
            _dictionaryDirty = false;
            DictionarySave.IsEnabled = DictionaryRevert.IsEnabled = false;
            DictionaryStatus.Text = "Saved. New rules work from your next dictation.";
        }
        catch (IOException ex) { DictionaryStatus.Text = "Could not save: " + ex.Message; }
        catch (UnauthorizedAccessException ex) { DictionaryStatus.Text = "Could not save: " + ex.Message; }
    }

    private void OnRevertDictionary(object sender, RoutedEventArgs e) => LoadDictionary();

    private static string SafeRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (IOException) { return ""; }
    }

    // ---- settings page buttons ------------------------------------------------------------------------------------------

    private void OnOpenModels(object sender, RoutedEventArgs e) { Directory.CreateDirectory(AppPaths.Models); App.Shell(AppPaths.Models); }
    private void OnOpenLog(object sender, RoutedEventArgs e) { if (File.Exists(AppPaths.Log)) App.Shell(AppPaths.Log); }
    private void OnOpenData(object sender, RoutedEventArgs e) => App.Shell(AppPaths.Root);
    private void OnOpenProject(object sender, RoutedEventArgs e) => App.Shell("https://github.com/techgniouss/VoiceWeave-Desktop");
    private void OnOpenLicences(object sender, RoutedEventArgs e)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY.txt");
        App.Shell(File.Exists(file) ? file : "https://github.com/techgniouss/VoiceWeave-Desktop/blob/main/desktop/licenses/THIRD-PARTY.txt");
    }

    private static string VersionText()
    {
        var info = FileVersionInfo.GetVersionInfo(typeof(MainWindow).Assembly.Location).ProductVersion ?? "";
        var plus = info.IndexOf('+');
        return plus > 0 ? info[..plus] : info;
    }
}
