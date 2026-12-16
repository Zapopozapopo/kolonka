using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Kolonka.AppCore.Services;
using Microsoft.Win32;

namespace Kolonka.App;

/// <summary><see cref="ISystemEvents"/> backed by <c>SystemEvents</c> (power, session), <c>NetworkChange</c> and a hidden window that receives the display-state and modern-standby power broadcasts.</summary>
public sealed class WindowsSystemEvents : ISystemEvents, IDisposable
{
    public event Action? Suspending;
    public event Action? Resumed;
    public event Action? NetworkChanged;
    public event Action<string>? SessionChanged;
    public event Action<string>? PowerEvent;

    private readonly PowerWindow? _window;

    public WindowsSystemEvents()
    {
        SystemEvents.PowerModeChanged += OnPower;
        SystemEvents.SessionSwitch += OnSession;
        NetworkChange.NetworkAddressChanged += OnNetAddr;
        NetworkChange.NetworkAvailabilityChanged += OnNetAvail;
        // Created on the UI thread (its message loop delivers the broadcasts). Best effort: without it the app still has the supervisor's own gap detection.
        try { _window = new PowerWindow(e => { try { PowerEvent?.Invoke(e); } catch { } }); }
        catch { _window = null; }
    }

    private void OnPower(object? sender, PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == PowerModes.Suspend) Suspending?.Invoke();
            else if (e.Mode == PowerModes.Resume) Resumed?.Invoke();
        }
        catch { /* a subscriber's problem must not break the OS event thread */ }
    }

    private void OnSession(object? sender, SessionSwitchEventArgs e)
    {
        try { SessionChanged?.Invoke(e.Reason.ToString()); } catch { }
    }

    private void OnNetAddr(object? sender, EventArgs e) { try { NetworkChanged?.Invoke(); } catch { } }
    private void OnNetAvail(object? sender, NetworkAvailabilityEventArgs e) { try { NetworkChanged?.Invoke(); } catch { } }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPower;
        SystemEvents.SessionSwitch -= OnSession;
        NetworkChange.NetworkAddressChanged -= OnNetAddr;
        NetworkChange.NetworkAvailabilityChanged -= OnNetAvail;
        _window?.Dispose();
    }

    /// <summary>
    /// Hidden top-level window registered for GUID_CONSOLE_DISPLAY_STATE (monitor off / on / dimmed), GUID_SYSTEM_AWAYMODE and suspend/resume
    /// notifications. On Modern Standby machines the monitor turning off and the PC napping do not raise <c>PowerModeChanged</c>, so without this the
    /// app would know nothing about them.
    /// </summary>
    private sealed class PowerWindow : NativeWindow, IDisposable
    {
        private const int WM_POWERBROADCAST = 0x0218, PBT_APMSUSPEND = 0x4, PBT_APMRESUMESUSPEND = 0x7, PBT_APMRESUMEAUTOMATIC = 0x12, PBT_POWERSETTINGCHANGE = 0x8013;
        private static Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
        private static Guid GuidAwayMode = new("98A7F580-01F7-48AA-9C0F-44352C29E5C0");

        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSetting, int flags);
        [DllImport("user32.dll")] private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr RegisterSuspendResumeNotification(IntPtr hRecipient, int flags);
        [DllImport("user32.dll")] private static extern bool UnregisterSuspendResumeNotification(IntPtr handle);

        private readonly Action<string> _raise;
        private IntPtr _hDisplay, _hAway, _hSuspend;
        private int _lastDisplay = -1;

        public PowerWindow(Action<string> raise)
        {
            _raise = raise;
            CreateHandle(new CreateParams { Caption = "Kolonka power events", Style = 0, ExStyle = 0x80 /* WS_EX_TOOLWINDOW */ });
            _hDisplay = RegisterPowerSettingNotification(Handle, ref GuidConsoleDisplayState, 0);
            _hAway = RegisterPowerSettingNotification(Handle, ref GuidAwayMode, 0);
            _hSuspend = RegisterSuspendResumeNotification(Handle, 0);
        }

        protected override void WndProc(ref Message m)
        {
            try
            {
                if (m.Msg == WM_POWERBROADCAST)
                {
                    int what = (int)(m.WParam.ToInt64() & 0xFFFFFFFF);
                    switch (what)
                    {
                        case PBT_APMSUSPEND: _raise(PowerEvents.Suspend); break;
                        case PBT_APMRESUMEAUTOMATIC: _raise(PowerEvents.ResumeAutomatic); break;
                        case PBT_APMRESUMESUSPEND: _raise(PowerEvents.ResumeUser); break;
                        case PBT_POWERSETTINGCHANGE: OnSetting(m.LParam); break;
                    }
                }
            }
            catch { /* never let a notification break the window procedure */ }
            base.WndProc(ref m);
        }

        private void OnSetting(IntPtr lParam)
        {
            // POWERBROADCAST_SETTING { GUID PowerSetting; DWORD DataLength; BYTE Data[] }
            var guid = Marshal.PtrToStructure<Guid>(lParam);
            int len = Marshal.ReadInt32(lParam, 16);
            if (len < 4) return;
            int value = Marshal.ReadInt32(lParam, 20);
            if (guid == GuidConsoleDisplayState)
            {
                if (value == _lastDisplay) return;
                _lastDisplay = value;
                _raise(value switch { 0 => PowerEvents.DisplayOff, 1 => PowerEvents.DisplayOn, 2 => PowerEvents.DisplayDimmed, _ => "display state " + value });
            }
            else if (guid == GuidAwayMode) _raise(value != 0 ? PowerEvents.AwayModeOn : PowerEvents.AwayModeOff);
        }

        public void Dispose()
        {
            if (_hDisplay != IntPtr.Zero) UnregisterPowerSettingNotification(_hDisplay);
            if (_hAway != IntPtr.Zero) UnregisterPowerSettingNotification(_hAway);
            if (_hSuspend != IntPtr.Zero) UnregisterSuspendResumeNotification(_hSuspend);
            _hDisplay = _hAway = _hSuspend = IntPtr.Zero;
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }
}
