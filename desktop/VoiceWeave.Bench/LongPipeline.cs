using VoiceWeave.Core;
using VoiceWeave.Engine;
using CoreDictionary = VoiceWeave.Core.Dictionary;

/// <summary>Feeds the English recordings back to back (gap between them) through the real pipeline and checks no words are lost.
/// Usage: long-pipeline modelsDir wavDir gapSeconds</summary>
static class LongPipeline
{
    public static int Run(string[] args)
    {
        var gap = double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
        using var asr = new Parakeet(args[1]);
        using var cleaner = new LlamaCleaner(args[1]);
        var pipeline = new DictationPipeline(new SpeechRouter(_ => asr, () => null, SpeechMode.English), new CleanupService(cleaner), CoreDictionary.Parse(""));
        var ids = new[] { 0, 1, 2, 3, 4, 5, 13, 14, 15, 16, 17 };
        var clips = ids.Select(i => LoadWav(Path.Combine(args[2], $"{i:00}.wav"))).ToList();
        var expectedWords = clips.Sum(c => Words(asr.Transcribe(c)));
        var audio = new List<float>();
        foreach (var c in clips) { audio.AddRange(c); audio.AddRange(new float[(int)(gap * 16000)]); }
        var session = pipeline.StartSession(Tone.Casual);
        var a = audio.ToArray();
        for (var i = 0; i < a.Length; i += 1600) session.Feed(a[i..Math.Min(a.Length, i + 1600)]);
        var r = session.Finish();
        Console.WriteLine($"LP audio {a.Length / 16000.0:F0}s gap {gap}s: expected words {expectedWords}, got {Words(r.Final)} (raw {Words(r.Raw)})");
        Console.WriteLine($"LP RAW: {r.Raw}\nLP FINAL: {r.Final}");
        return 0;
    }
    static int Words(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    static float[] LoadWav(string path)
    {
        var b = File.ReadAllBytes(path); int p = 12;
        while (p + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, p, 4); int n = BitConverter.ToInt32(b, p + 4);
            if (id == "data") { var f = new float[Math.Min(n, b.Length - p - 8) / 2]; for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, p + 8 + 2 * i) / 32768f; return f; }
            p += 8 + n;
        }
        return Array.Empty<float>();
    }
}
