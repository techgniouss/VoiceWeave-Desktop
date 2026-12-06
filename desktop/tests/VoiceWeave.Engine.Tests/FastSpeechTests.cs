using VoiceWeave.Engine;

namespace VoiceWeave.Engine.Tests;

public class FastSpeechTests
{
    [Fact]
    public void FastEnglishPack_UsesTheSmallModelFilesAndStillFetchesTheCleanupModel()
    {
        var fast = LanguagePacks.For(Language.English, fastEnglish: true);
        var standard = LanguagePacks.For(Language.English);

        Assert.All(Parakeet.FastFiles, f => Assert.StartsWith("parakeet-110m/", f.Name));
        Assert.Equal(Parakeet.FastFiles.Select(f => f.Name).Append(LlamaCleaner.File.Name), fast.Files.Select(f => f.Name));
        Assert.Equal(Parakeet.Files.Select(f => f.Name).Append(LlamaCleaner.File.Name), standard.Files.Select(f => f.Name));
        // the standard pack is what it always was: asking without the flag changes nothing
        Assert.Equal(standard.Files.Select(f => f.Sha256), LanguagePacks.For(Language.English, fastEnglish: false).Files.Select(f => f.Sha256));
    }

    [Fact]
    public void FastFiles_ArePinnedBySizeAndHash()
    {
        Assert.All(Parakeet.FastFiles, f =>
        {
            Assert.Matches("^[0-9a-f]{64}$", f.Sha256);
            Assert.True(f.Size > 0);
            Assert.StartsWith(Parakeet.FastMirrorBase, f.Url);                                  // our own copy first
            Assert.Single(f.FallbackUrls!);
            Assert.Contains("66a4fa70643dc7ce25c9b38b2f87e1b35ddad33d", f.FallbackUrls![0]);     // the original: one fixed commit, not "main"
        });
    }

    private static string SpeechListPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            foreach (var candidate in new[] { Path.Combine(dir.FullName, "mirror", "speech-files.txt"), Path.Combine(dir.FullName, "desktop", "mirror", "speech-files.txt") })
                if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("desktop/mirror/speech-files.txt was not found above the test folder.");
    }

    [Fact]
    public void MirrorList_MatchesTheFilesTheAppPins()
    {
        var listed = File.ReadAllLines(SpeechListPath()).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#'))
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToDictionary(p => p[0], p => (Sha: p[1], Size: long.Parse(p[2]), Url: p[3]));
        Assert.Equal(Parakeet.FastFiles.Select(f => f.Url[Parakeet.FastMirrorBase.Length..]).OrderBy(x => x), listed.Keys.OrderBy(x => x));
        foreach (var spec in Parakeet.FastFiles)
        {
            var entry = listed[spec.Url[Parakeet.FastMirrorBase.Length..]];
            Assert.Equal(spec.Sha256, entry.Sha);
            Assert.Equal(spec.Size, entry.Size);
            Assert.Equal(spec.FallbackUrls![0], entry.Url);
        }
    }

    [Fact]
    public void OtherLanguages_AreNotAffectedByTheFlag()
    {
        foreach (var language in new[] { Language.Telugu, Language.Hindi, Language.Tamil })
            Assert.Equal(LanguagePacks.For(language).Files.Select(f => f.Name), LanguagePacks.For(language, fastEnglish: true).Files.Select(f => f.Name));
    }

    private sealed class CountingAsr(string name, Action<string> onDispose) : IAsr
    {
        public string Transcribe(float[] pcm16k) => name;
        public void Dispose() => onDispose(name);
    }

    [Fact]
    public async Task Reset_LoadsTheEngineAgainFromTheCurrentPack_AndKeepsHandlesWorking()
    {
        var fast = false;
        var disposed = new List<string>();
        LanguagePack Pack(Language l) => new(l, Array.Empty<ModelSpec>(), _ => new CountingAsr(fast ? "fast" : "standard", disposed.Add));
        using var http = new HttpClient();
        using var engines = new EngineManager(new ModelManager(http), Path.GetTempPath(), Pack);

        await engines.EnsureReadyAsync(Language.English);
        var handle = engines.Get(Language.English);
        Assert.Equal("standard", handle.Transcribe(new float[16000]));

        fast = true;
        engines.Reset(Language.English);
        Assert.False(engines.IsReady(Language.English));
        Assert.Equal("fast", handle.Transcribe(new float[16000])); // the old handle loads the new model by itself

        for (var i = 0; i < 100 && disposed.Count == 0; i++) await Task.Delay(20);
        Assert.Equal(new[] { "standard" }, disposed); // the old recogniser was released, the new one is in use
    }
}
