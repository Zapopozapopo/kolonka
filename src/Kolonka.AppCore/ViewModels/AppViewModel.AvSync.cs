using Kolonka.AppCore.Services;

namespace Kolonka.AppCore.ViewModels;

/// <summary>Everything the "Browser sync" tab shows: the /av-sync endpoint state and where the extension lives.</summary>
public sealed partial class AppViewModel
{
    private AvSyncServer? _avSync;

    /// <summary>The loopback endpoint for the browser extension (owned by the app). Setting it makes the tab live.</summary>
    public AvSyncServer? AvSync
    {
        get => _avSync;
        set
        {
            if (_avSync != null) _avSync.StateChanged -= OnAvSyncChanged;
            _avSync = value;
            if (_avSync != null) _avSync.StateChanged += OnAvSyncChanged;
            RaiseAvSync();
        }
    }

    /// <summary>Folder with the unpacked extension, or null when it was not found next to the app.</summary>
    public string? ExtensionFolder { get; set; }
    public bool ExtensionFolderFound => !string.IsNullOrEmpty(ExtensionFolder);
    public string ExtensionFolderText => ExtensionFolderFound ? ExtensionFolder! : "Extension folder not found next to Kolonka.exe (use the zip/installer build, or the browser-extension\\extension folder of the repository).";

    private void OnAvSyncChanged() => _ui.Post(RaiseAvSync);
    private void RaiseAvSync()
    {
        OnPropertyChanged(nameof(AvSyncState));
        OnPropertyChanged(nameof(AvSyncHeadline));
        OnPropertyChanged(nameof(AvSyncDetail));
    }

    /// <summary>Traffic-light for the tab: 0 = not available, 1 = waiting for streaming, 2 = ready for the extension.</summary>
    public int AvSyncState => _avSync == null || _avSync.LastError != null ? 0 : _avSync.IsListening ? 2 : 1;

    public string AvSyncHeadline => AvSyncState switch
    {
        2 => $"Ready: the extension will move browser audio {VideoDelayMs:0} ms earlier",
        1 => "Waiting: starts as soon as a speaker is playing",
        _ => _avSync == null ? "Not available" : "Cannot start the local sync service",
    };

    public string AvSyncDetail => AvSyncState switch
    {
        2 => $"Local service on 127.0.0.1:{_avSync!.Port}, answering only while you stream. {VideoDelayText}.",
        1 => "Nothing listens on the network while no speaker is playing. Turn a speaker on, then the extension can read the delay.",
        _ => _avSync?.LastError ?? "The sync service was not created.",
    };
}
