using System.Buffers.Binary;
using Kolonka.AppCore.Services;
using Kolonka.AppCore.Settings;
using Kolonka.AppCore.Video;
using Xunit;

namespace Kolonka.Tests;

public class VideoTests
{
    [Fact]
    public void Budget_IsPlayoutPlusSystemPlusTrim_NeverNegative()
    {
        Assert.Equal(750 + LatencyBudget.SystemLatencyMs + 20, LatencyBudget.TotalDelayMs(0.75, 20));
        Assert.Equal(0, LatencyBudget.TotalDelayMs(0.1, -5000));
    }

    [Fact]
    public void Vlc_UsesNegativeAudioDesyncInMilliseconds()
    {
        var a = VideoCommand.Arguments(PlayerKind.Vlc, "https://example.org/v", 843.4);
        Assert.Equal(new[] { "--audio-desync=-843", "https://example.org/v" }, a);
    }

    [Fact]
    public void Mpv_UsesNegativeAudioDelayInSeconds_InvariantCulture()
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fr-FR");
            Assert.Equal(new[] { "--audio-delay=-0.843", "C:\v.mp4" }, VideoCommand.Arguments(PlayerKind.Mpv, "C:\v.mp4", 843));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = old; }
    }

    [Fact]
    public void Format_QuotesPathsWithSpaces() =>
        Assert.Equal(@"""C:\Program Files\v\vlc.exe"" --audio-desync=-1 ""my clip.mp4""", VideoCommand.Format(@"C:\Program Files\v\vlc.exe", VideoCommand.Arguments(PlayerKind.Vlc, "my clip.mp4", 1)));

    [Fact]
    public void Locator_PrefersCustomPath_ThenVlcThenMpv()
    {
        Func<string, string?> env = n => n switch { "ProgramFiles" => @"C:\PF", "PATH" => @"C:\tools;C:\bin", "LOCALAPPDATA" => @"C:\L", _ => null };
        var vlc = Path.Combine(@"C:\PF", "VideoLAN", "VLC", "vlc.exe");
        var mpv = Path.Combine(@"C:\bin", "mpv.exe");
        Assert.Equal(PlayerKind.Vlc, PlayerLocator.Find("auto", null, p => p == vlc || p == mpv, env)!.Kind);
        Assert.Equal(PlayerKind.Mpv, PlayerLocator.Find("auto", null, p => p == mpv, env)!.Kind);
        Assert.Equal(PlayerKind.Mpv, PlayerLocator.Find("mpv", null, p => p == vlc || p == mpv, env)!.Kind);
        Assert.Null(PlayerLocator.Find("vlc", null, p => p == mpv, env));
        Assert.Equal(@"D:\x\mpv.exe", PlayerLocator.Find("auto", @"D:\x\mpv.exe", p => p == @"D:\x\mpv.exe", env)!.Path);
        Assert.Null(PlayerLocator.Find("auto", null, _ => false, env));
        Assert.Contains("VLC", PlayerLocator.InstallHint("auto"));
    }

    [Fact]
    public void TestClip_IsAWellFormedAvi()
    {
        var ms = new MemoryStream();
        SyncTestClip.Write(ms);
        var b = ms.ToArray();
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(b, 0, 4));
        Assert.Equal(b.Length - 8, (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4)));
        Assert.Equal("AVI ", System.Text.Encoding.ASCII.GetString(b, 8, 4));
        // 200 video + 200 audio chunks, each indexed
        var text = System.Text.Encoding.Latin1.GetString(b);
        Assert.Equal(400, CountOf(text, "00db"));   // 200 chunks + 200 idx1 entries
        Assert.True(CountOf(text, "01wb") >= 200);
        Assert.Contains("idx1", text);
    }

    static int CountOf(string s, string needle) { int n = 0, i = 0; while ((i = s.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += 4; } return n; }

    sealed class FakeVideo : IVideoLauncher
    {
        public PlayerInfo? Player = new(PlayerKind.Vlc, @"C:\vlc.exe");
        public List<(string Target, double Ms)> Launches = new();
        public PlayerInfo? FindPlayer(string preferred, string? customPath) => Player;
        public string Launch(PlayerInfo p, string target, double delayMs) { Launches.Add((target, delayMs)); return "cmd " + target; }
        public string CreateTestClip() => @"C:\clip.avi";
    }

    static (Kolonka.AppCore.ViewModels.AppViewModel Vm, FakeVideo V) Make()
    {
        var v = new FakeVideo();
        var vm = new Kolonka.AppCore.ViewModels.AppViewModel(new FakeDiscovery(), new FakeReceivers(), new SettingsService(new MemoryStore(), TimeSpan.FromMinutes(5)),
            new FakeAudioDevices(), new FakeAutostart(), new FakeNotifier(), new ImmediateDispatcher(), new LogBuffer(), null, v);
        return (vm, v);
    }

    [Fact]
    public void PlayVideo_UsesCurrentDelayAndTrim_AndValidatesInput()
    {
        var (vm, v) = Make();
        vm.PlayVideo();
        Assert.Empty(v.Launches);                                  // nothing entered
        vm.VideoSource = "not a url or file";
        vm.PlayVideo();
        Assert.Empty(v.Launches);
        vm.LatencySeconds = 1.0; vm.VideoTrimMs = 30;
        vm.VideoSource = "https://example.org/watch";
        vm.PlayVideo();
        var l = Assert.Single(v.Launches);
        Assert.Equal(1000 + LatencyBudget.SystemLatencyMs + 30, l.Ms);
        Assert.Contains("1123", vm.VideoDelayText);
    }

    [Fact]
    public void TestSync_PlaysTheGeneratedClip_AndMissingPlayerGivesAHint()
    {
        var (vm, v) = Make();
        vm.TestSync();
        Assert.Equal(@"C:\clip.avi", Assert.Single(v.Launches).Target);
        v.Player = null; v.Launches.Clear();
        vm.TestSync();
        Assert.Empty(v.Launches);
        Assert.Contains("player", vm.VideoStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Settings_SanitizeVideoFields()
    {
        var s = new AppSettings { VideoPlayer = "Bogus", VideoPlayerPath = " ", VideoTrimMs = 99999 }.Sanitize();
        Assert.Equal("auto", s.VideoPlayer); Assert.Null(s.VideoPlayerPath); Assert.Equal(2000, s.VideoTrimMs);
        Assert.Equal("mpv", new AppSettings { VideoPlayer = "MPV" }.Sanitize().VideoPlayer);
        Assert.Equal(0.75, AppSettings.DefaultLatencySeconds);
    }
}
