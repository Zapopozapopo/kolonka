using NAudio.CoreAudioApi;

namespace Kolonka.Audio;

/// <summary>Render-device (speaker/headphone/virtual cable) enumeration. Loopback capture targets these.</summary>
public static class AudioDevices
{
    public static IReadOnlyList<AudioDeviceInfo> ListRenderDevices()
    {
        using var en = new MMDeviceEnumerator();
        string? defId = TryDefaultId(en);
        var list = new List<AudioDeviceInfo>();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (d) list.Add(new AudioDeviceInfo(d.ID, d.FriendlyName, d.ID == defId));
        }
        return list;
    }

    public static AudioDeviceInfo? GetDefaultRenderDevice()
    {
        using var en = new MMDeviceEnumerator();
        try
        {
            using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return new AudioDeviceInfo(d.ID, d.FriendlyName, true);
        }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    /// <summary>Finds a device by exact id, else by case-insensitive name substring (first match).</summary>
    public static AudioDeviceInfo? Find(string idOrName)
    {
        var all = ListRenderDevices();
        return all.FirstOrDefault(d => d.Id == idOrName)
            ?? all.FirstOrDefault(d => d.Name.Contains(idOrName, StringComparison.OrdinalIgnoreCase));
    }

    private static string? TryDefaultId(MMDeviceEnumerator en)
    {
        try { using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); return d.ID; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }
}
