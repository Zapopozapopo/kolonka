using System.Net;
using Kolonka.Core.Discovery;

namespace Kolonka.Tests;

public class DiscoveryTests
{
    // Anonymised fixture modelled on the HomePod mini (see docs/RECON.md). No real names/ids/addresses.
    private static AirPlayDevice HomePod(Dictionary<string, string>? overrides = null)
    {
        var txt = new Dictionary<string, string>
        {
            ["features"] = "0x4A7FCA00,0x3C356BD0",
            ["flags"] = "0x4a0c04",
            ["model"] = "AudioAccessory5,1",
            ["deviceid"] = "AA:BB:CC:DD:EE:FF",
            ["pk"] = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff",
            ["pi"] = "00000000-1111-2222-3333-444444444444",
            ["gid"] = "55555555-6666-7777-8888-999999999999",
            ["srcvers"] = "1005.13.2",
            ["osvers"] = "27.2",
            ["acl"] = "0",
        };
        if (overrides != null) foreach (var kv in overrides) txt[kv.Key] = kv.Value;
        return AirPlayDevice.FromTxt("Test Speaker", "test-speaker.local", 7000,
            new[] { IPAddress.Parse("fe80::1"), IPAddress.Parse("192.0.2.10") }, txt);
    }

    [Fact]
    public void Features_lo_hi_hex_is_combined_into_64_bits()
    {
        Assert.True(AirPlayTxtParser.TryParseFeatures("0x4A7FCA00,0x3C356BD0", out var f));
        Assert.Equal(0x3C356BD04A7FCA00UL, f);
    }

    [Theory]
    [InlineData("0x1", 1UL)]
    [InlineData("0X10,0x1", 0x1_0000_0010UL)]
    [InlineData(" 4A7FCA00 , 3C356BD0 ", 0x3C356BD04A7FCA00UL)]
    public void Features_accepts_variants(string input, ulong expected)
    {
        Assert.True(AirPlayTxtParser.TryParseFeatures(input, out var f));
        Assert.Equal(expected, f);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("zz,1")]
    [InlineData("1,2,3")]
    [InlineData("0x1FFFFFFFF,0")]
    public void Features_rejects_garbage(string? input)
    {
        Assert.False(AirPlayTxtParser.TryParseFeatures(input, out var f));
        Assert.Equal(0UL, f);
    }

    [Fact]
    public void Flags_parse_hex_and_decimal()
    {
        Assert.True(AirPlayTxtParser.TryParseFlags("0x4a0c04", out var h));
        Assert.Equal(0x4a0c04, h);
        Assert.True(AirPlayTxtParser.TryParseFlags("132", out var d));
        Assert.Equal(132, d);
        Assert.False(AirPlayTxtParser.TryParseFlags("nope", out _));
    }

    [Fact]
    public void HomePod_fields_are_parsed()
    {
        var d = HomePod();
        Assert.Equal("AudioAccessory5,1", d.Model);
        Assert.Equal("1005.13.2", d.SourceVersion);
        Assert.Equal("27.2", d.OsVersion);
        Assert.Equal(0, d.AccessControl);
        Assert.Equal(0x3C356BD04A7FCA00UL, d.Features);
        Assert.Equal(0x4a0c04, d.Flags);
        Assert.NotNull(d.PublicKey);
        Assert.NotNull(d.PairingId);
        Assert.NotNull(d.GroupId);
        Assert.NotNull(d.DeviceId);
    }

    [Fact]
    public void HomePod_capabilities()
    {
        var d = HomePod();
        Assert.True(d.SupportsAudio);
        Assert.True(d.SupportsBufferedAudio);
        Assert.True(d.SupportsPtp);
        Assert.True(d.SupportsTransientPairing);
        Assert.True(d.SupportsHomeKitPairing);
        Assert.False(d.RequiresPin);
        Assert.False(d.RequiresPassword);
        Assert.False(d.HasAccessControl);
        Assert.True(d.IsAirPlay2Audio);
        Assert.True(d.CanStreamWithoutInteraction);
    }

    [Fact]
    public void IPv4_is_preferred_over_IPv6()
    {
        var d = HomePod();
        Assert.Equal(IPAddress.Parse("192.0.2.10"), d.PreferredAddress);
        Assert.Single(d.IPv4Addresses);
        Assert.Single(d.IPv6Addresses);
    }

    [Fact]
    public void Link_local_IPv4_is_ranked_last()
    {
        var d = AirPlayDevice.FromTxt("x", null, 7000,
            new[] { IPAddress.Parse("169.254.1.1"), IPAddress.Parse("192.0.2.5") },
            new Dictionary<string, string>());
        Assert.Equal(IPAddress.Parse("192.0.2.5"), d.PreferredAddress);
    }

    [Fact]
    public void Pin_and_password_flags_block_interaction_free_streaming()
    {
        var pin = HomePod(new() { ["flags"] = "0x4a0c0c" }); // + 0x8
        Assert.True(pin.RequiresPin);
        Assert.False(pin.CanStreamWithoutInteraction);

        var pw = HomePod(new() { ["flags"] = "0x4a0c84" }); // + 0x80
        Assert.True(pw.RequiresPassword);
        Assert.False(pw.CanStreamWithoutInteraction);
    }

    [Fact]
    public void Acl_above_zero_is_access_control()
    {
        var d = HomePod(new() { ["acl"] = "1" });
        Assert.True(d.HasAccessControl);
        Assert.False(d.CanStreamWithoutInteraction);
    }

    [Fact]
    public void Missing_transient_bit_is_detected()
    {
        // clear bit 48 in the high word: 0x3C356BD0 -> 0x3C346BD0
        var d = HomePod(new() { ["features"] = "0x4A7FCA00,0x3C346BD0" });
        Assert.False(d.SupportsTransientPairing);
        Assert.True(d.IsAirPlay2Audio);
        Assert.False(d.CanStreamWithoutInteraction);
    }

    [Fact]
    public void Device_without_audio_bit_is_not_an_audio_receiver()
    {
        var d = HomePod(new() { ["features"] = "0x0,0x3C356BD0" });
        Assert.False(d.SupportsAudio);
        Assert.False(d.IsAirPlay2Audio);
    }

    [Fact]
    public void Txt_keys_are_case_insensitive_and_legacy_aliases_work()
    {
        var d = AirPlayDevice.FromTxt("x", null, 7000, new[] { IPAddress.Loopback },
            new Dictionary<string, string> { ["FT"] = "0x200,0x0", ["SF"] = "0x8", ["AM"] = "Foo1,1" });
        Assert.True(d.SupportsAudio);
        Assert.True(d.RequiresPin);
        Assert.Equal("Foo1,1", d.Model);
    }

    [Fact]
    public void Missing_fields_default_safely()
    {
        var d = AirPlayDevice.FromTxt("x", null, 7000, Array.Empty<IPAddress>(), new Dictionary<string, string>());
        Assert.Equal(0UL, d.Features);
        Assert.Null(d.PreferredAddress);
        Assert.False(d.IsAirPlay2Audio);
    }
}
