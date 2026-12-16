using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Kolonka.AppCore.ViewModels;

namespace Kolonka.App;

public partial class SettingsWindow : Window
{
    private readonly AppViewModel _vm;

    internal SettingsWindow(AppViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Icon = IconFactory.CreateWindowIcon();
        SourceInitialized += (_, _) => Native.StyleWindow(this, ThemeManager.AppsUseDark);
        // keep the log scrolled to the newest line
        LogBox.TextChanged += (_, _) => LogBox.ScrollToEnd();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AppViewModel.AvSyncState)) UpdateDot(); };
        UpdateDot();
    }

    internal void SelectTab(int index) { if (index >= 0 && index < Tabs.Items.Count) Tabs.SelectedIndex = index; }

    private void UpdateDot()
    {
        var key = _vm.AvSyncState switch { 2 => "OkFg", 1 => "WarnFg", _ => "ErrorFg" };
        Dot.Fill = (Brush)FindResource(key);
    }

    private void OpenBrowser(string exe, string url, string name)
    {
        try { Process.Start(new ProcessStartInfo(exe, url) { UseShellExecute = true }); }
        catch
        {
            try { Clipboard.SetText(url); } catch { }
            MessageBox.Show(this, $"Could not start {name}. The address {url} was copied: paste it into {name}'s address bar.", "Kolonka", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
    private void OnOpenChrome(object sender, RoutedEventArgs e) => OpenBrowser("chrome.exe", "chrome://extensions", "Chrome");
    private void OnOpenEdge(object sender, RoutedEventArgs e) => OpenBrowser("msedge.exe", "edge://extensions", "Edge");

    private void OnOpenExtensionFolder(object sender, RoutedEventArgs e)
    {
        if (!_vm.ExtensionFolderFound) { MessageBox.Show(this, _vm.ExtensionFolderText, "Kolonka"); return; }
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _vm.ExtensionFolder + "\"") { UseShellExecute = true }); } catch { }
    }

    private void OnCopyExtensionPath(object sender, RoutedEventArgs e)
    {
        if (!_vm.ExtensionFolderFound) { MessageBox.Show(this, _vm.ExtensionFolderText, "Kolonka"); return; }
        try { Clipboard.SetText(_vm.ExtensionFolder!); } catch { }
    }

    private void OnCopySanitizedLog(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_vm.SanitizedLogText()); } catch (Exception ex) { _vm.LogText += Environment.NewLine + "copy failed: " + ex.Message; }
    }

    private void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_vm.BuildDiagnostics()); } catch (Exception ex) { _vm.VideoStatus = "copy failed: " + ex.Message; }
    }

    private void OnCopyLog(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_vm.LogText); } catch (Exception ex) { _vm.LogText += Environment.NewLine + "copy failed: " + ex.Message; }
    }
}
