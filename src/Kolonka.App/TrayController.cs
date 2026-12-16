using System.Drawing;
using System.Windows.Forms;
using Kolonka.AppCore.Services;

namespace Kolonka.App;

/// <summary>The notification-area icon: left click toggles the popup, right click shows the menu. Also the app's <see cref="INotifier"/> (balloon/toast).</summary>
internal sealed class TrayController : INotifier, IDisposable
{
    private readonly NotifyIcon _icon;
    private Icon? _current;
    private bool _streaming;

    public event Action? Clicked, SettingsRequested, QuitRequested;

    public TrayController()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Kolonka", null, (_, _) => Clicked?.Invoke());
        menu.Items.Add("Settings…", null, (_, _) => SettingsRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => QuitRequested?.Invoke());
        _icon = new NotifyIcon { ContextMenuStrip = menu, Text = "Kolonka" };
        _icon.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) Clicked?.Invoke(); };
        RefreshIcon();
        _icon.Visible = true;
    }

    public void SetStreaming(bool streaming)
    {
        if (_streaming == streaming) return;
        _streaming = streaming;
        RefreshIcon();
    }

    /// <summary>Re-draws the icon (call when the Windows taskbar theme changes).</summary>
    public void RefreshIcon()
    {
        var next = IconFactory.CreateTrayIcon(ThemeManager.TaskbarUsesDark, _streaming);
        _icon.Icon = next;
        _current?.Dispose();
        _current = next;
    }

    public void SetTooltip(string text) => _icon.Text = text.Length > 63 ? text[..63] : text; // NotifyIcon limit

    public void Info(string title, string message) => _icon.ShowBalloonTip(4000, title, message, ToolTipIcon.Info);
    public void Error(string title, string message) => _icon.ShowBalloonTip(6000, title, message, ToolTipIcon.Error);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _current?.Dispose();
    }
}
