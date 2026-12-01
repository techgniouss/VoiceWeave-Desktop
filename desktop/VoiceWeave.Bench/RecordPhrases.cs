using NAudio.Wave;
using VoiceWeave.Win;

/// <summary>
/// Record a reference phrase list from the default microphone to en1.wav, en2.wav ... (16 kHz mono 16-bit).
/// Usage: record-phrases &lt;outDir&gt;   (outDir must hold refs.txt, one phrase per line)
/// </summary>
static class RecordPhrases
{
    public static async Task<int> Run(string[] args)
    {
        if (args.Length < 2) { Console.WriteLine("usage: record-phrases <outDir>"); return 1; }
        var dir = args[1];
        var refs = File.ReadAllLines(Path.Combine(dir, "refs.txt"));
        Console.WriteLine("Mic: " + string.Join(" | ", WaveInMic.DeviceNames()));
        Console.WriteLine("For each phrase: Enter, beep, read it aloud, Enter again. No time limit.\n");
        for (var i = 0; i < refs.Length; i++)
        {
            Console.WriteLine($"[{i + 1}/{refs.Length}] {refs[i]}");
            Console.Write("  Press Enter, wait for the beep, then read it. ");
            Console.ReadLine();
            var samples = new List<float>();
            using var mic = new WaveInMic();
            mic.Samples += s => { lock (samples) samples.AddRange(s); };
            mic.Start();
            await Task.Delay(500);
            Console.Beep(880, 200);
            Console.Write("  ● recording - press Enter when you finish. ");
            Console.ReadLine();
            mic.Stop();
            float[] all; lock (samples) all = samples.ToArray();
            using (var w = new WaveFileWriter(Path.Combine(dir, $"en{i + 1}.wav"), new WaveFormat(16000, 16, 1)))
                w.WriteSamples(all, 0, all.Length);
            var peak = all.Length == 0 ? 0 : all.Max(Math.Abs);
            Console.WriteLine($"  saved en{i + 1}.wav, peak {peak:F2}{(peak < 0.02f ? "  (VERY QUIET)" : "")}\n");
        }
        Console.WriteLine("Done.");
        return 0;
    }
}
