using System.Diagnostics;
using VoiceWeave.Core;
using VoiceWeave.Engine;

/// <summary>
/// Where does the time go between key release and text? Times load, recognition, the cleanup gate and the cleanup model,
/// per recording, with the models warm, and the one-off costs (cold load, first call).
/// Usage: latency &lt;modelsDir&gt; &lt;wavDir&gt; [--cleanup-model path.gguf] [--threads N]
/// </summary>
static class LatencyBench
{
    public static int Run(string[] args)
    {
        if (args.Length < 3) { Console.WriteLine("usage: latency <modelsDir> <wavDir> [--cleanup-model path] [--threads N]"); return 1; }
        string? Arg(string n) => Array.IndexOf(args, n) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var models = args[1];
        var wavDir = args[2];
        var threads = int.TryParse(Arg("--threads"), out var t) ? t : 4;
        var cleanupPath = Arg("--cleanup-model");

        var sw = Stopwatch.StartNew();
        using var asr = new Parakeet(models, threads);
        Console.WriteLine($"Parakeet load: {sw.Elapsed.TotalSeconds:F2}s");

        sw.Restart();
        using var cleaner = new LlamaCleaner(models, threads);
        if (cleanupPath != null) cleaner.UseModel(cleanupPath);
        cleaner.Warm();
        Console.WriteLine($"Cleanup model load: {sw.Elapsed.TotalSeconds:F2}s ({Path.GetFileName(cleanupPath ?? "cleanup-1-q8_0.gguf")})");
        var service = new CleanupService(cleaner);

        var phrases = File.ReadAllLines(Path.Combine(wavDir, "phrases.txt"));
        var english = new[] { 0, 1, 2, 3, 4, 5, 13, 14, 15, 16, 17 };

        // First calls after load are slower than later ones: show it.
        var first = Load(Path.Combine(wavDir, "03.wav"));
        sw.Restart(); asr.Transcribe(first); var asrFirst = sw.Elapsed.TotalSeconds;
        sw.Restart(); asr.Transcribe(first); var asrSecond = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"ASR first call {asrFirst:F2}s, second call {asrSecond:F2}s");
        sw.Restart(); service.Run("um so i think we should meet on friday at three pm", Tone.Casual, Array.Empty<string>());
        Console.WriteLine($"Cleanup first call {sw.Elapsed.TotalSeconds:F2}s");
        sw.Restart(); service.Run("um so i think we should meet on friday at three pm", Tone.Casual, Array.Empty<string>());
        Console.WriteLine($"Cleanup second call {sw.Elapsed.TotalSeconds:F2}s\n");

        Console.WriteLine($"{"#",3} {"audio",6} {"asr",6} {"asr/x",6} {"gate",5} {"cleanup",8}  text");
        double sumAsr = 0, sumClean = 0, sumAudio = 0;
        foreach (var i in english)
        {
            var audio = Load(Path.Combine(wavDir, $"{i:00}.wav"));
            var secs = audio.Length / 16000.0;
            sw.Restart();
            var raw = asr.Transcribe(audio);
            var asrT = sw.Elapsed.TotalSeconds;
            var corrected = raw;
            var gate = CleanupGate.NeedsCleanup(CleanupGate.StripNoise(CleanupGate.CollapseRepeats(corrected)));
            sw.Restart();
            var final = service.Run(corrected, Tone.Casual, Array.Empty<string>());
            var cleanT = sw.Elapsed.TotalSeconds;
            sumAsr += asrT; sumClean += cleanT; sumAudio += secs;
            Console.WriteLine($"{i,3} {secs,5:F1}s {asrT,5:F2}s {asrT / secs,5:F2}x {(gate ? "MODEL" : "skip"),5} {cleanT,7:F2}s  {final}");
        }
        Console.WriteLine($"\ntotal audio {sumAudio:F1}s  asr {sumAsr:F2}s  cleanup {sumClean:F2}s");
        return 0;
    }

    static float[] Load(string path)
    {
        var b = File.ReadAllBytes(path);
        int p = 12;
        while (p + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, p, 4);
            int n = BitConverter.ToInt32(b, p + 4);
            if (id == "data")
            {
                var f = new float[Math.Min(n, b.Length - p - 8) / 2];
                for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, p + 8 + 2 * i) / 32768f;
                return f;
            }
            p += 8 + n;
        }
        return Array.Empty<float>();
    }
}
