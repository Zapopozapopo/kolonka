using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.ViewModels;
using Forms = System.Windows.Forms;

namespace Kolonka.App;

public partial class PopupWindow : Window
{
    private DateTime _hiddenAt = DateTime.MinValue;

    private AppViewModel Vm => (AppViewModel)DataContext;
    private void OnPlayVideo(object sender, RoutedEventArgs e) => Vm.PlayVideo();
    private void OnTestSync(object sender, RoutedEventArgs e) => Vm.TestSync();
    private void OnBrowseVideo(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Pick a video", Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.webm;*.m4v;*.wmv|All files|*.*" };
        if (dlg.ShowDialog(this) == true) Vm.VideoSource = dlg.FileName;
    }

    public event Action? SettingsRequested, LogRequested, QuitRequested;

    internal PopupWindow(AppViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Icon = IconFactory.CreateWindowIcon();
        LatencyBox.ItemsSource = AppViewModel.LatencyChoices;
        SilenceBox.ItemsSource = Enum.GetValues<SilenceMode>();
        TimeoutBox.ItemsSource = AppViewModel.SilenceTimeoutOptions;
        PlayerBox.ItemsSource = new[] { "auto", "vlc", "mpv" };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) => vm.PollLevel();
        IsVisibleChanged += (_, _) => { if (IsVisible) timer.Start(); else { timer.Stop(); vm.CaptureLevel = 0; } };
        vm.Devices.CollectionChanged += (_, _) => UpdateEmptyHint(vm);
        UpdateEmptyHint(vm);
        Deactivated += (_, _) => HidePopup();
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) HidePopup(); };
        LatencyMsBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) LatencyMsBox.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource(); };
    }

    private void UpdateEmptyHint(AppViewModel vm) =>
        EmptyHint.Visibility = vm.Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public void HidePopup()
    {
        if (!IsVisible) return;
        _hiddenAt = DateTime.UtcNow;
        Hide();
    }

    /// <summary>True when the popup was just dismissed by the same click that is now asking to toggle it (focus loss precedes the tray click).</summary>
    public bool JustHidden => (DateTime.UtcNow - _hiddenAt).TotalMilliseconds < 300;

    /// <summary>Shows the popup next to the mouse (a tray click) or in the bottom-right corner of the primary work area.</summary>
    public void ShowNearTray(bool atCursor)
    {
        ((AppViewModel)DataContext).RefreshSources();
        Native.StyleWindow(this, ThemeManager.AppsUseDark);
        Native.MoveTo(this, -20000, -20000);
        Show();
        UpdateLayout();

        var cursor = Forms.Cursor.Position;
        var screen = atCursor ? Forms.Screen.FromPoint(cursor) : Forms.Screen.PrimaryScreen ?? Forms.Screen.AllScreens[0];
        var wa = screen.WorkingArea;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int w = (int)(ActualWidth * scale), h = (int)(ActualHeight * scale), margin = (int)(8 * scale);
        int x = atCursor ? Math.Clamp(cursor.X - w / 2, wa.Left + margin, wa.Right - w - margin) : wa.Right - w - margin;
        bool lower = !atCursor || cursor.Y > wa.Top + wa.Height / 2;
        int y = lower ? wa.Bottom - h - margin : wa.Top + margin;
        _x = x; _lower = lower; _anchorPx = lower ? wa.Bottom - margin : wa.Top + margin;
        Native.MoveTo(this, x, y);
        Activate();
    }

    private int _x, _anchorPx; private bool _lower;

    /// <summary>The window grows with its content (an expanded section, a new device): keep it glued to the edge it was anchored to.</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (!IsVisible || !_lower) return;
        int h = (int)(ActualHeight * VisualTreeHelper.GetDpi(this).DpiScaleX);
        Native.MoveTo(this, _x, _anchorPx - h);
    }

    private void OnSettings(object sender, RoutedEventArgs e) { HidePopup(); SettingsRequested?.Invoke(); }
    private void OnLog(object sender, RoutedEventArgs e) { HidePopup(); LogRequested?.Invoke(); }
    private void OnQuit(object sender, RoutedEventArgs e) { HidePopup(); QuitRequested?.Invoke(); }
}
