using System.IO;
using System.Text.Json;

namespace VoiceWeave.App;

/// <summary>Per-user locations under %LOCALAPPDATA%\VoiceWeave.</summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceWeave");
    /// <summary>A models folder remembered in settings.json; the environment variable still wins when it is set.</summary>
    public static string? ModelsFolderSetting { get; set; }
    public static string Models =>
        Environment.GetEnvironmentVariable("VOICEWEAVE_MODELS") is { Length: > 0 } fromEnvironment ? fromEnvironment
        : ModelsFolderSetting is { Length: > 0 } fromSettings ? fromSettings
        : Path.Combine(Root, "models");
    public static string Dictionary => Path.Combine(Root, "dictionary.txt");
    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string History => Path.Combine(Root, "history.jsonl");
    public static string Log => Path.Combine(Root, "log.txt");
}

/// <summary>Small remembered preferences: whether the floating bar shows and where it sits.</summary>
public sealed class Settings
{
    public bool BarVisible { get; set; } = true;
    public double? BarLeft { get; set; }
    public double? BarTop { get; set; }

    /// <summary>Where the speech models live, if not the default folder under %LOCALAPPDATA%\VoiceWeave\models.</summary>
    public string? ModelsFolder { get; set; }

    /// <summary>Spoken language: en, te, hi or ta.</summary>
    public string Language { get; set; } = "en";

    /// <summary>True once the "still running in the tray" hint has been shown (it is shown only once).</summary>
    public bool TrayHintShown { get; set; }

    /// <summary>True once the welcome page has been dismissed.</summary>
    public bool WelcomeDismissed { get; set; }

    /// <summary>Keep a list of past dictations (text only).</summary>
    public bool KeepHistory { get; set; } = true;

    /// <summary>How many days history is kept; 0 means keep it until the user deletes it.</summary>
    public int HistoryDays { get; set; } = 30;

    /// <summary>Add a dictionary rule when the user corrects a word in the text box after a dictation.</summary>
    public bool LearnCorrections { get; set; } = true;

    /// <summary>Choose how casual the cleaned-up text is from the program being typed into (chat relaxed, mail formal). Off by default.</summary>
    public bool ToneByApp { get; set; }

    /// <summary>Keep the speech and cleanup models in memory all the time (about 1.5 GB) so dictation starts instantly. Off: they load when you start dictating and are released after a few idle minutes.</summary>
    public bool KeepModelsLoaded { get; set; }

    /// <summary>Use the small English speech model (110M Parakeet): about 2.7 times quicker and 700 MB lighter, a little less accurate on noisy speech and unusual names. Off by default.</summary>
    public bool FastSpeech { get; set; }

    /// <summary>Use a smaller, quicker 4-bit copy of the cleanup model (made once on this computer). Its answers differ slightly; on by default because cleanup is the slowest step.</summary>
    public bool FasterCleanup { get; set; } = true;

    /// <summary>Use the cleanup model at all. Off: numbers, times, addresses, capitals and full stops are still fixed by rules, but fillers like "you know" and "no wait" corrections stay as spoken, and the 640 MB model is not downloaded.</summary>
    public bool CleanupModel { get; set; } = true;

    /// <summary>Name of the microphone to record from; empty means the Windows default input.</summary>
    public string MicDevice { get; set; } = "";

    /// <summary>Show the cleanup model the person's newest dictionary terms so it spells them their way. Slower, so off by default.</summary>
    public bool VocabularyCleanup { get; set; }

    /// <summary>Also fix words that sound like a dictionary term ("Sreekant" for Srikanth). It is a guess, so it can be turned off.</summary>
    public bool SoundAlikeMatching { get; set; } = true;

    /// <summary>Write Telugu, Hindi and Tamil in English letters ("nenu repu") instead of their own script.</summary>
    public bool RomanOutput { get; set; } = true;

    /// <summary>Look for a newer release on GitHub at start-up and every few hours. Nothing installs without a click.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Start a hands-free dictation when the wake phrase is heard. Off until the user turns it on (it needs a small extra model).</summary>
    public bool WakeWordEnabled { get; set; }

    /// <summary>What to say to start listening. Plain English words; the user can change it.</summary>
    public string WakeWordPhrase { get; set; } = "hey voice";

    /// <summary>How sure the model must be before it reacts (0 to 1). Raise it if it starts by mistake, lower it if it misses you.</summary>
    public float WakeWordThreshold { get; set; } = 0.2f;

    /// <summary>How strongly the phrase is favoured over other sounds. Higher finds it more easily and also fires more falsely.</summary>
    public float WakeWordBoost { get; set; } = 3.0f;

    /// <summary>Only react to the wake phrase when it is spoken loudly, as when close to the microphone, so a TV or people across the room do not start it.</summary>
    public bool WakeWordCloseOnly { get; set; } = true;

    /// <summary>How loud the phrase must be for <see cref="WakeWordCloseOnly"/> (0 to 1; normal speech at the microphone is around 0.08 to 0.15, a TV across the room 0.01 to 0.03).</summary>
    public float WakeWordMinLevel { get; set; } = 0.04f;

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new Settings(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new Settings(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a lost position is not worth a crash */ }
    }
}
