using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace VoiceWeave.App;

/// <summary>
/// After a model is released, .NET and Windows still hold on to the freed pages for a while. This collects the managed heap and
/// asks Windows to take back the process's unused memory, so Task Manager shows what the app really needs right now.
/// </summary>
public static class MemoryTrim
{
    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

    private static int _pending;

    /// <summary>Trims in a moment, once, however many times it is asked for in a row (a release often comes in pieces).</summary>
    public static void Soon()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            Interlocked.Exchange(ref _pending, 0);
            Now();
        });
    }

    public static void Now()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { /* a trim that did not happen costs nothing */ }
    }
}
