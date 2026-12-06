using System.Diagnostics;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Sampling;
using LLama.Native;

/// <summary>Splits cleanup time into prompt evaluation and generation, per model file and thread count.
/// Usage: cleanup-profile &lt;gguf&gt; [&lt;gguf&gt;...]  (env THREADS=3,4,6)  |  cleanup-profile --quantize &lt;in&gt; &lt;out&gt; &lt;ftype&gt;</summary>
static class CleanupProfile
{
    static readonly string[] Samples =
    {
        "i think we should meet on friday at three pm",
        "the invoice is for two thousand five hundred dollars and it is due in thirty days",
        "email me at emily dot carter at example dot com",
        "send the report to john no wait to maria by friday",
        "so basically the thing is that you know the deploy failed because the config was wrong and i mean we need to fix it before monday morning or else the whole release slips",
    };

    public static int Run(string[] args)
    {
        if (args.Length >= 5 && args[1] == "--quantize")
        {
            NativeApi.llama_empty_call();
            var ft = Enum.Parse<LLamaFtype>(args[4]);
            var sw0 = Stopwatch.StartNew();
            var ok = LLamaQuantizer.Quantize(args[2], args[3], ft, allowRequantize: true);
            Console.WriteLine($"QUANT {ok} {sw0.Elapsed.TotalSeconds:F0}s {new FileInfo(args[3]).Length / 1e6:F0}MB");
            return 0;
        }
        var threadList = (Environment.GetEnvironmentVariable("THREADS") ?? "4").Split(',').Select(int.Parse).ToArray();
        foreach (var path in args.Skip(1))
        foreach (var threads in threadList)
        {
            var sw = Stopwatch.StartNew();
            var p = new ModelParams(path) { ContextSize = 512, GpuLayerCount = 0, Threads = threads, FlashAttention = true };
            using var w = LLamaWeights.LoadFromFile(p);
            var load = sw.Elapsed.TotalSeconds;
            var ex = new StatelessExecutor(w, p);
            Once(ex, Samples[0]); // warm
            Console.WriteLine($"RESULT == {Path.GetFileName(path)} threads={threads} load={load:F2}s");
            double tot = 0;
            foreach (var s in Samples)
            {
                var (first, total, n, text) = Once(ex, s);
                tot += total;
                Console.WriteLine($"RESULT  prompt+1st {first * 1000,5:F0}ms  total {total * 1000,5:F0}ms  tokens {n,3}  gen {(n > 1 ? (total - first) / (n - 1) * 1000 : 0),4:F0}ms/tok | {text}");
            }
            Console.WriteLine($"RESULT  sum {tot:F2}s");
        }
        return 0;
    }

    static (double first, double total, int n, string text) Once(StatelessExecutor ex, string text)
    {
        var infer = new InferenceParams { MaxTokens = Math.Min(140, text.Length / 3 + 12), AntiPrompts = new[] { "\n" }, SamplingPipeline = new GreedySamplingPipeline() };
        var sw = Stopwatch.StartNew();
        double first = 0; int n = 0; var sb = new StringBuilder();
        foreach (var piece in ex.InferAsync($"tone: casual\ntext: {text}\nout:\n", infer).ToBlockingEnumerable())
        {
            if (n == 0) first = sw.Elapsed.TotalSeconds;
            n++; sb.Append(piece);
        }
        return (first, sw.Elapsed.TotalSeconds, n, sb.ToString().Trim());
    }
}
