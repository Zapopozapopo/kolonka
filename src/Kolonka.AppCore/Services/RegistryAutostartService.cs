using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Kolonka.AppCore.Services;

/// <summary>Launch at login through <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>. Key path and value name are injectable so tests never touch the real entry.</summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryAutostartService : IAutostartService
{
    public const string DefaultRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _keyPath, _valueName, _command;

    public RegistryAutostartService(string exePath, string valueName = "Kolonka", string keyPath = DefaultRunKey)
    {
        _command = "\"" + exePath + "\"";
        _valueName = valueName;
        _keyPath = keyPath;
    }

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(_keyPath);
            return key?.GetValue(_valueName) is string;
        }
    }

    public void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(_keyPath);
        if (enabled) key.SetValue(_valueName, _command, RegistryValueKind.String);
        else key.DeleteValue(_valueName, throwOnMissingValue: false);
    }
}
