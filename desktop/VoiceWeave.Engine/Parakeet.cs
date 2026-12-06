using SherpaOnnx;
using VoiceWeave.Core;

namespace VoiceWeave.Engine;

public interface IAsr : IDisposable
{
    string Transcribe(float[] pcm16k);
}

/// <summary>NVIDIA Parakeet TDT 0.6B v2 (int8), or the 110M version, through sherpa-onnx. English, with punctuation and capitalisation.</summary>
public sealed class Parakeet : IAsr
{
    public const int SampleRate = 16000;
    public const int MaxChunkSeconds = 30;

    public static readonly ModelSpec[] Files =
    {
        new("parakeet-v2/encoder.int8.onnx", Url("encoder.int8.onnx"), "92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b", 652_282_309),
        new("parakeet-v2/decoder.int8.onnx", Url("decoder.int8.onnx"), "4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41", 7_257_753),
        new("parakeet-v2/joiner.int8.onnx", Url("joiner.int8.onnx"), "77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428", 1_739_080),
        new("parakeet-v2/tokens.txt", Url("tokens.txt"), "ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d", 9_384),
    };

    private static string Url(string file) =>
        "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/main/" + file;

    /// <summary>
    /// The 110M-parameter Parakeet (int8): about 2.7 times quicker and a third of the memory, equally accurate on clear speech,
    /// less so on noisy speech and unusual names. Pinned to one commit of a public copy; the hashes make the origin irrelevant.
    /// </summary>
    public static readonly ModelSpec[] FastFiles =
    {
        Fast("encoder.int8.onnx", "0f35509ddeb9b39002fb077d979a9fe74f06eb0bc4dd5c34f512f82e5111d657", 131_113_202),
        Fast("decoder.int8.onnx", "f7c331c5504c2e593c76ed22b728e3f554af6c4a383dde862e719ced08b1da19", 3_955_863),
        Fast("joiner.int8.onnx", "bf7dff69e9f2cdbe9943d70da358f38b361c115ba0105bae7e908e0d6ec782f6", 1_411_403),
        Fast("tokens.txt", "450e56bd2f036fe5b6aa821865838cc5aa9d8b0106134ce9a9ba0664abe6cd10", 9_953),
    };

    // Our own copy first (desktop/mirror/speech-files.txt and its workflow make and verify it); the public copy it came from is the fallback.
    public const string FastMirrorBase = "https://github.com/techgniouss/VoiceWeave-Desktop/releases/download/mirror-speech-v1/";
    public const string FastOriginalBase = "https://huggingface.co/punitd/sherpa-onnx-nemo-parakeet_tdt_transducer_110m-en-36000-int8/resolve/66a4fa70643dc7ce25c9b38b2f87e1b35ddad33d/";

    private static ModelSpec Fast(string file, string sha256, long size) =>
        new("parakeet-110m/" + file, FastMirrorBase + "parakeet-110m-" + file, sha256, size, null, null, new[] { FastOriginalBase + file });

    private readonly OfflineRecognizer _recognizer;

    /// <param name="modelDir">Directory containing the files from <see cref="Files"/> under <c>parakeet-v2/</c> (or <see cref="FastFiles"/> under <c>parakeet-110m/</c>).</param>
    /// <param name="fast">Use the 110M model instead of the 0.6B one.</param>
    public Parakeet(string modelDir, int threads = 4, bool fast = false)
    {
        var dir = Path.Combine(modelDir, fast ? "parakeet-110m" : "parakeet-v2");
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = SampleRate;
        config.FeatConfig.FeatureDim = fast ? 80 : 128;
        config.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
        config.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.int8.onnx");
        config.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.int8.onnx");
        config.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.Debug = 0;
        _recognizer = new OfflineRecognizer(config);
    }

    public string Transcribe(float[] pcm16k)
    {
        if (pcm16k.Length == 0) return "";
        var parts = new List<string>();
        foreach (var chunk in AudioChunker.Split(pcm16k, SampleRate, MaxChunkSeconds))
        {
            using var stream = _recognizer.CreateStream();
            stream.AcceptWaveform(SampleRate, chunk);
            _recognizer.Decode(stream);
            var text = stream.Result.Text.Trim();
            if (text.Length > 0) parts.Add(text);
        }
        return string.Join(' ', parts);
    }

    public void Dispose() => _recognizer.Dispose();
}
