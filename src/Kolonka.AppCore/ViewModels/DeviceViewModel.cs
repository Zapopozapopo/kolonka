using CommunityToolkit.Mvvm.ComponentModel;
using Kolonka.Core.Discovery;

namespace Kolonka.AppCore.ViewModels;

/// <summary>Connected = the receiver answers AND audio is being captured; NoAudio/NotResponding/Paused refine "connected" with what the engine truthfully knows.</summary>
public enum DeviceUiState { Off, Connecting, Connected, Reconnecting, Error, Offline, NoAudio, NotResponding, Paused }

/// <summary>One receiver row in the popup.</summary>
public sealed partial class DeviceViewModel : ObservableObject
{
    private readonly AppViewModel _owner;
    private bool _silent;

    public string Key { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private AirPlayDevice? _device;
    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private DeviceUiState _state = DeviceUiState.Offline;
    [ObservableProperty] private string? _detail;
    /// <summary>The user's switch. Setting it (from the UI) asks the owner to connect/disconnect.</summary>
    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private double _volume;
    [ObservableProperty] private double _offsetMs;

    internal int ReconnectEpisode;

    internal DeviceViewModel(AppViewModel owner, string key, string name, double volume, double offsetMs)
    {
        _owner = owner; Key = key; _name = name; _volume = volume; _offsetMs = offsetMs;
    }

    public string StatusText => State switch
    {
        DeviceUiState.Off => "Off",
        DeviceUiState.Connecting => "Connecting…",
        DeviceUiState.Connected => "Connected",
        DeviceUiState.NoAudio => "Capture lost: restoring…",
        DeviceUiState.NotResponding => "Not responding: reconnecting…",
        DeviceUiState.Paused => "Paused: no sound",
        DeviceUiState.Reconnecting => "Reconnecting…",
        DeviceUiState.Error => string.IsNullOrEmpty(Detail) ? "Error" : "Error: " + Detail,
        DeviceUiState.Offline => "Not found on the network",
        _ => "",
    };

    public bool CanToggle => IsAvailable || IsOn;
    public bool IsBusy => State is DeviceUiState.Connecting or DeviceUiState.Reconnecting or DeviceUiState.NoAudio or DeviceUiState.NotResponding;
    public string VolumeText => $"{Volume:P0}";

    /// <summary>Changes <see cref="IsOn"/> without triggering a connect/disconnect.</summary>
    internal void SetIsOnSilently(bool on) { _silent = true; try { IsOn = on; } finally { _silent = false; } }

    partial void OnIsOnChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggle));
        if (!_silent) _owner.OnUserToggled(this, value);
    }
    partial void OnIsAvailableChanged(bool value) => OnPropertyChanged(nameof(CanToggle));
    partial void OnVolumeChanged(double value) { OnPropertyChanged(nameof(VolumeText)); _owner.OnVolumeChanged(this); }
    partial void OnOffsetMsChanged(double value) => _owner.OnOffsetChanged(this);
    partial void OnStateChanged(DeviceUiState value) { OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(IsBusy)); }
    partial void OnDetailChanged(string? value) => OnPropertyChanged(nameof(StatusText));
}
