# Prints the WASAPI shared-mode engine period range of the default render device (IAudioClient3.GetSharedModeEnginePeriod).
# default == min  -> the driver offers no shorter period, so no loopback-latency gain is possible.
# min < default   -> a silent render stream at the minimum period could make loopback capture deliver audio more often.
# Read-only: opens no stream, changes nothing.   powershell -ExecutionPolicy Bypass -File scripts\probe-engine-period.ps1
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCom { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator {
    int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice {
    int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    int OpenPropertyStore(int access, out IntPtr props);
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}

[ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient3 {
    // IAudioClient
    int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
    int GetBufferSize(out uint frames);
    int GetStreamLatency(out long latency);
    int GetCurrentPadding(out uint frames);
    int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
    int GetMixFormat(out IntPtr format);
    int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    int Start();
    int Stop();
    int Reset();
    int SetEventHandle(IntPtr h);
    int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    // IAudioClient2
    int IsOffloadCapable(int category, out bool capable);
    int SetClientProperties(IntPtr props);
    int GetBufferSizeLimits(IntPtr format, bool eventDriven, out long minDuration, out long maxDuration);
    // IAudioClient3
    int GetSharedModeEnginePeriod(IntPtr format, out uint defaultFrames, out uint fundamentalFrames, out uint minFrames, out uint maxFrames);
    int GetCurrentSharedModeEnginePeriod(out IntPtr format, out uint currentFrames);
    int InitializeSharedAudioStream(int streamFlags, uint periodFrames, IntPtr format, IntPtr sessionGuid);
}

public static class EnginePeriodProbe {
    public static string Run() {
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        IMMDevice dev; Marshal.ThrowExceptionForHR(en.GetDefaultAudioEndpoint(0, 1, out dev)); // eRender, eMultimedia
        string id; dev.GetId(out id);
        Guid iid = new Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"); object o;
        Marshal.ThrowExceptionForHR(dev.Activate(ref iid, 23, IntPtr.Zero, out o));
        var ac = (IAudioClient3)o;
        IntPtr fmt; Marshal.ThrowExceptionForHR(ac.GetMixFormat(out fmt));
        int rate = Marshal.ReadInt32(fmt, 4);   // WAVEFORMATEX.nSamplesPerSec
        int ch = Marshal.ReadInt16(fmt, 2);
        uint def, fund, min, max;
        Marshal.ThrowExceptionForHR(ac.GetSharedModeEnginePeriod(fmt, out def, out fund, out min, out max));
        IntPtr cf; uint cur; Marshal.ThrowExceptionForHR(ac.GetCurrentSharedModeEnginePeriod(out cf, out cur));
        Func<uint, string> ms = delegate(uint f) { return f + " frames = " + (1000.0 * f / rate).ToString("0.00") + " ms"; };
        return "mix format: " + rate + " Hz, " + ch + " ch\n" +
               "default period : " + ms(def) + "\n" +
               "current period : " + ms(cur) + "\n" +
               "minimum period : " + ms(min) + "\n" +
               "maximum period : " + ms(max) + "\n" +
               "step           : " + fund + " frames\n" +
               (min < def ? "=> the driver offers a shorter period than the default: worth trying."
                          : "=> minimum equals default: no gain possible on this device.");
    }
}
"@
[EnginePeriodProbe]::Run()
