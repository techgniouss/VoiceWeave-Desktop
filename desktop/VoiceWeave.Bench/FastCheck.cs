using System.Diagnostics;
using VoiceWeave.Engine;

/// <summary>Downloads the small English model the way the app does (hash-checked), loads it through the engine manager and recognises WAVs.
/// Usage: fast-check modelsDir wav [wav ...]</summary>
static class FastCheck
{
    public static async Task<int> Run(string[] args)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var engines = new EngineManager(new ModelManager(http), args[1], l => LanguagePacks.For(l, fastEnglish: true));
        var sw = Stopwatch.StartNew();
        var last = -1;
        await engines.EnsureDownloadedAsync(Language.English, new Progress<double>(p => { var pct = (int)(p * 10); if (pct != last) { last = pct; Console.WriteLine($"FAST download {p:P0}"); } }));
        Console.WriteLine($"FAST downloaded+verified in {sw.Elapsed.TotalSeconds:F1}s");
        sw.Restart();
        await engines.EnsureReadyAsync(Language.English);
        Console.WriteLine($"FAST loaded in {sw.Elapsed.TotalSeconds:F1}s");
        var asr = engines.Get(Language.English);
        foreach (var file in args.Skip(2))
        {
            var audio = AsrWav.Load(file);
            sw.Restart();
            var text = asr.Transcribe(audio);
            Console.WriteLine($"FAST {audio.Length / 16000.0:F1}s audio, {sw.Elapsed.TotalSeconds:F2}s: {text}");
        }
        return 0;
    }
}

static class AsrWav
{
    public static float[] Load(string path)
    {
        var b = File.ReadAllBytes(path); int p = 12;
        while (p + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, p, 4); int n = BitConverter.ToInt32(b, p + 4);
            if (id == "data") { if (n < 0 || n > b.Length - p - 8) n = b.Length - p - 8; var f = new float[n / 2]; for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, p + 8 + 2 * i) / 32768f; return f; }
            p += 8 + n;
        }
        return Array.Empty<float>();
    }
}
