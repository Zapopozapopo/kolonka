using System.Runtime;
using System.Runtime.InteropServices;

namespace Kolonka.Audio;

/// <summary>
/// Which real-time tunings the audio send pump applies. Defaults are what the product uses: only the measured wins are on (see docs/LATENCY.md); the others stay available for experiments;
/// the CLI can switch each one off to measure its effect.
/// </summary>
public sealed record PumpTuning
{
    /// <summary>timeBeginPeriod(1) for the lifetime of the pump: sleeps and timers wake within ~1 ms instead of ~15.6 ms.</summary>
    public bool HighResTimer { get; init; } = true;
    /// <summary>Register the WASAPI capture thread with MMCSS ("Pro Audio"; also the pump thread when <see cref="DedicatedThread"/> is on).</summary>
    public bool Mmcss { get; init; } = true;
    /// <summary>Run the pump on its own thread instead of a thread-pool task (required for MMCSS to be meaningful).</summary>
    public bool DedicatedThread { get; init; } = true;
    /// <summary>GCSettings.LatencyMode = SustainedLowLatency while the pump runs (blocking gen2 collections are avoided).</summary>
    public bool SustainedLowLatencyGc { get; init; } = false;

    public static PumpTuning Default { get; } = new();
    public static PumpTuning None { get; } = new() { Mmcss = false };
    /// <summary>Everything on (what the sweep measured as "all tunings").</summary>
    public static PumpTuning All { get; } = new() { HighResTimer = true, Mmcss = true, DedicatedThread = true, SustainedLowLatencyGc = true };
}

/// <summary>Windows-only helpers behind <see cref="PumpTuning"/>. Every call is best effort and a no-op on other platforms.</summary>
public static class PlatformTuning
{
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll", SetLastError = true)] static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)] struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState state, int size);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

    /// <summary>
    /// Windows 11 may put a background/tray process into "efficiency mode" (EcoQoS) and ignore its timer-resolution requests when it has no visible
    /// window. This opts the process out of both (execution-speed throttling and IGNORE_TIMER_RESOLUTION). Returns false if unsupported.
    /// </summary>
    public static bool DisablePowerThrottling()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var s = new PowerThrottlingState { Version = 1, ControlMask = 1 | 4, StateMask = 0 };
            return SetProcessInformation(GetCurrentProcess(), 4 /* ProcessPowerThrottling */, ref s, Marshal.SizeOf<PowerThrottlingState>());
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetThreadInformation(IntPtr thread, int infoClass, ref PowerThrottlingState state, int size);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();

    /// <summary>Opts the CALLING thread out of EcoQoS / execution-speed throttling (per-thread THREAD_POWER_THROTTLING_STATE), on top of the process-wide opt-out. Call on the capture and pump threads.</summary>
    public static bool DisableThreadThrottling()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var s = new PowerThrottlingState { Version = 1, ControlMask = 1, StateMask = 0 };
            return SetThreadInformation(GetCurrentThread(), 3 /* ThreadPowerThrottling */, ref s, Marshal.SizeOf<PowerThrottlingState>());
        }
        catch { return false; }
    }

    sealed class Scope : IDisposable
    {
        readonly Action _undo; int _done;
        public Scope(Action undo) { _undo = undo; }
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) try { _undo(); } catch { } }
    }

    /// <summary>Requests a 1 ms system timer resolution until the returned scope is disposed.</summary>
    public static IDisposable BeginTimerResolution(uint ms = 1)
    {
        if (!OperatingSystem.IsWindows()) return new Scope(() => { });
        try { if (timeBeginPeriod(ms) != 0) return new Scope(() => { }); } catch { return new Scope(() => { }); }
        return new Scope(() => timeEndPeriod(ms));
    }

    /// <summary>
    /// Registers the calling thread with MMCSS under <paramref name="task"/> and sets its priority to AboveNormal. Dispose on the same thread.
    /// Returns an inert scope when MMCSS is unavailable.
    /// </summary>
    public static IDisposable EnterMmcss(string task = "Pro Audio")
    {
        if (!OperatingSystem.IsWindows()) return new Scope(() => { });
        try
        {
            uint idx = 0;
            var h = AvSetMmThreadCharacteristicsW(task, ref idx);
            var old = Thread.CurrentThread.Priority;
            try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }
            DisableThreadThrottling();
            return new Scope(() => { if (h != IntPtr.Zero) AvRevertMmThreadCharacteristics(h); try { Thread.CurrentThread.Priority = old; } catch { } });
        }
        catch { return new Scope(() => { }); }
    }

    /// <summary>Sets <see cref="GCSettings.LatencyMode"/> to SustainedLowLatency until disposed (restores the previous mode).</summary>
    public static IDisposable SustainedLowLatencyGc()
    {
        var old = GCSettings.LatencyMode;
        try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { return new Scope(() => { }); }
        return new Scope(() => { try { GCSettings.LatencyMode = old; } catch { } });
    }
}
