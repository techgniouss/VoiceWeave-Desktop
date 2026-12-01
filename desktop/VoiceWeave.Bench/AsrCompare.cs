using System.Diagnostics;
using System.Text.RegularExpressions;
using SherpaOnnx;

/// <summary>
/// Compare two Parakeet model folders on the same WAVs (16 kHz mono 16-bit).
/// Usage: asr-compare &lt;dirA&gt; &lt;dirB&gt; &lt;wavDir&gt;   (wavDir holds enN.wav; reference is the Nth English line of the sample csv, passed in refs.txt next to the wavs)
/// </summary>
static class AsrCompare
{
    public static int Run(string[] args)
    {
        if (args.Length < 4) { Console.WriteLine("usage: asr-compare <dirA> <dirB> <wavDir>"); return 1; }
        var dirs = new[] { args[1], args[2] };
        var wavDir = args[3];
        var refs = File.ReadAllLines(Path.Combine(wavDir, "refs.txt"));
        var wavs = Directory.GetFiles(wavDir, "*.wav").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        var audio = wavs.Select(Load).ToArray();

        foreach (var dir in dirs)
        {
            var load = Stopwatch.StartNew();
            using var rec = Make(dir);
            Console.WriteLine($"\n== {Path.GetFileName(dir)}  (load {load.Elapsed.TotalSeconds:F1}s)");
            Decode(rec, audio[0]); // warm-up
            int errs = 0, words = 0; double total = 0;
            for (int i = 0; i < wavs.Length; i++)
            {
                var sw = Stopwatch.StartNew();
                var text = Decode(rec, audio[i]);
                total += sw.Elapsed.TotalSeconds;
                var r = Words(refs[i]); var h = Words(text);
                var e = Distance(r, h); errs += e; words += r.Length;
                Console.WriteLine($"  {Path.GetFileName(wavs[i])} {sw.Elapsed.TotalSeconds:F2}s err={e}\n    ref: {refs[i]}\n    got: {text}");
            }
            Console.WriteLine($"  WER {100.0 * errs / words:F1}% ({errs}/{words})  avg decode {total / wavs.Length:F2}s");
        }
        return 0;
    }

    static OfflineRecognizer Make(string dir)
    {
        var c = new OfflineRecognizerConfig();
        c.FeatConfig.SampleRate = 16000;
        if (File.Exists(Path.Combine(dir, "conv_frontend.onnx")))
        {
            c.ModelConfig.Qwen3Asr.ConvFrontend = Path.Combine(dir, "conv_frontend.onnx");
            c.ModelConfig.Qwen3Asr.Encoder = Path.Combine(dir, "encoder.int8.onnx");
            c.ModelConfig.Qwen3Asr.Decoder = Path.Combine(dir, "decoder.int8.onnx");
            c.ModelConfig.Qwen3Asr.Tokenizer = Path.Combine(dir, "tokenizer");
            c.ModelConfig.NumThreads = 4;
            return new OfflineRecognizer(c);
        }
        c.FeatConfig.FeatureDim = 128;
        c.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
        c.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.int8.onnx");
        c.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.int8.onnx");
        c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        c.ModelConfig.NumThreads = 4;
        c.ModelConfig.ModelType = "nemo_transducer";
        return new OfflineRecognizer(c);
    }

    static string Decode(OfflineRecognizer rec, float[] pcm)
    {
        using var s = rec.CreateStream();
        s.AcceptWaveform(16000, pcm);
        rec.Decode(s);
        return s.Result.Text.Trim();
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
            p += 8 + n + (n & 1);
        }
        throw new InvalidDataException(path);
    }

    static string[] Words(string t) => Regex.Split(t.ToLowerInvariant(), @"[\s,.;:!?]+").Where(w => w.Length > 0).ToArray();

    static int Distance(string[] r, string[] h)
    {
        var prev = Enumerable.Range(0, h.Length + 1).ToArray();
        for (int i = 1; i <= r.Length; i++)
        {
            var cur = new int[h.Length + 1]; cur[0] = i;
            for (int j = 1; j <= h.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
            prev = cur;
        }
        return prev[h.Length];
    }
}
