using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SherpaOnnx;

/// <summary>
/// One speech model against a folder of WAVs with refs.tsv (file TAB reference text): word error rate, speed, load time, memory.
/// Usage: asr-matrix &lt;name&gt; &lt;parakeet|moonshine&gt; &lt;modelDir&gt; &lt;audioDir&gt; [--threads N] [--out hyps.tsv]
/// </summary>
static class AsrMatrix
{
    public static int Run(string[] args)
    {
        string? Arg(string n) => Array.IndexOf(args, n) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var name = args[1]; var kind = args[2]; var dir = args[3]; var audioDir = args[4];
        var threads = int.TryParse(Arg("--threads"), out var t) ? t : 4;
        var rows = File.ReadAllLines(Path.Combine(audioDir, "refs.tsv")).Where(l => l.Contains('\t')).Select(l => l.Split('\t', 2)).ToList();

        var load = Stopwatch.StartNew();
        using var rec = Make(kind, dir, threads);
        var loadS = load.Elapsed.TotalSeconds;
        Decode(rec, Load(Path.Combine(audioDir, rows[0][0]))); // warm-up, not counted

        var perSet = new Dictionary<string, (int errs, int words, double audio, double time, int n)>();
        var hyps = new StringBuilder();
        foreach (var r in rows)
        {
            var audio = Load(Path.Combine(audioDir, r[0]));
            var sw = Stopwatch.StartNew();
            var hyp = Decode(rec, audio);
            var secs = sw.Elapsed.TotalSeconds;
            var refW = Norm(r[1]); var hypW = Norm(hyp);
            var e = Distance(refW, hypW);
            var set = Regex.Replace(Path.GetFileNameWithoutExtension(r[0]), @"-\d+$", "");
            perSet.TryGetValue(set, out var s);
            perSet[set] = (s.errs + e, s.words + refW.Length, s.audio + audio.Length / 16000.0, s.time + secs, s.n + 1);
            hyps.AppendLine($"{r[0]}\t{e}\t{string.Join(' ', refW)}\t{string.Join(' ', hypW)}	{hyp}");
        }
        if (Arg("--out") is { } o) File.WriteAllText(o, hyps.ToString());
        var peakMb = Process.GetCurrentProcess().PeakWorkingSet64 / 1048576;
        var all = perSet.Values.Aggregate((a, b) => (a.errs + b.errs, a.words + b.words, a.audio + b.audio, a.time + b.time, a.n + b.n));
        foreach (var (set, v) in perSet.OrderBy(k => k.Key))
            Console.WriteLine($"MATRIX {name,-14} {set,-10} n={v.n,3} WER {100.0 * v.errs / v.words,5:F1}%  speed {v.audio / v.time,5:F1}x  avg/clip {v.time / v.n:F2}s");
        Console.WriteLine($"MATRIX {name,-14} {"ALL",-10} n={all.n,3} WER {100.0 * all.errs / all.words,5:F1}%  speed {all.audio / all.time,5:F1}x  avg/clip {all.time / all.n:F2}s  load {loadS:F1}s  peakRAM {peakMb}MB");
        return 0;
    }

    static OfflineRecognizer Make(string kind, string dir, int threads)
    {
        var c = new OfflineRecognizerConfig();
        c.FeatConfig.SampleRate = 16000;
        c.ModelConfig.NumThreads = threads;
        c.ModelConfig.Debug = 0;
        if (kind is "parakeet" or "parakeet80")
        {
            c.FeatConfig.FeatureDim = kind == "parakeet" ? 128 : 80;
            c.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
            c.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.int8.onnx");
            c.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.int8.onnx");
            c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
            c.ModelConfig.ModelType = "nemo_transducer";
        }
        else if (kind == "moonshine")
        {
            c.ModelConfig.Moonshine.Preprocessor = Path.Combine(dir, "preprocess.onnx");
            c.ModelConfig.Moonshine.Encoder = Path.Combine(dir, "encode.int8.onnx");
            c.ModelConfig.Moonshine.UncachedDecoder = Path.Combine(dir, "uncached_decode.int8.onnx");
            c.ModelConfig.Moonshine.CachedDecoder = Path.Combine(dir, "cached_decode.int8.onnx");
            c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        }
        else if (kind == "moonshine2")
        {
            c.ModelConfig.Moonshine.Encoder = Path.Combine(dir, "encoder_model.ort");
            c.ModelConfig.Moonshine.MergedDecoder = Path.Combine(dir, "decoder_model_merged.ort");
            c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        }
        else throw new ArgumentException("kind");
        return new OfflineRecognizer(c);
    }

    static string Decode(OfflineRecognizer rec, float[] audio)
    {
        var parts = new List<string>();
        for (var i = 0; i < audio.Length; i += 30 * 16000)
        {
            using var s = rec.CreateStream();
            s.AcceptWaveform(16000, audio[i..Math.Min(audio.Length, i + 30 * 16000)]);
            rec.Decode(s);
            parts.Add(s.Result.Text.Trim());
        }
        return string.Join(' ', parts);
    }

    // Lower case, no punctuation, digits written as words, so "3 PM" and "three p m" count the same.
    static string[] Norm(string s)
    {
        s = s.ToLowerInvariant().Replace('’', '\'').Replace("-", " ");
        s = Regex.Replace(s, @"\d[\d,]*(?:\.\d+)?", m => Words(m.Value));
        s = Regex.Replace(s, @"[^a-z' ]", " ");
        return s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    static readonly string[] Ones = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
    static readonly string[] Tens = { "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };
    static string Words(string digits)
    {
        digits = digits.Replace(",", "");
        if (digits.Contains('.')) return string.Join(' ', digits.Select(c => c == '.' ? "point" : Ones[c - '0']));
        if (!long.TryParse(digits, out var n)) return digits;
        return Spell(n);
    }
    static string Spell(long n)
    {
        if (n < 20) return Ones[n];
        if (n < 100) return Tens[n / 10] + (n % 10 > 0 ? " " + Ones[n % 10] : "");
        if (n < 1000) return Ones[n / 100] + " hundred" + (n % 100 > 0 ? " " + Spell(n % 100) : "");
        if (n < 1_000_000) return Spell(n / 1000) + " thousand" + (n % 1000 > 0 ? " " + Spell(n % 1000) : "");
        return Spell(n / 1_000_000) + " million" + (n % 1_000_000 > 0 ? " " + Spell(n % 1_000_000) : "");
    }

    static int Distance(string[] a, string[] b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    static float[] Load(string path)
    {
        var b = File.ReadAllBytes(path); int p = 12;
        while (p + 8 <= b.Length)
        {
            var id = Encoding.ASCII.GetString(b, p, 4); int n = BitConverter.ToInt32(b, p + 4);
            if (id == "data") { if (n < 0 || n > b.Length - p - 8) n = b.Length - p - 8; var f = new float[n / 2]; for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, p + 8 + 2 * i) / 32768f; return f; }
            p += 8 + n;
        }
        return Array.Empty<float>();
    }
}
