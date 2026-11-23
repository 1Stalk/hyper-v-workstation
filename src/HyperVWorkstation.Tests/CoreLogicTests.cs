using System.Collections.ObjectModel;
using System.IO;
using HyperVWorkstation.Models;
using HyperVWorkstation.Services;
using HyperVWorkstation.ViewModels;
using Xunit;

namespace HyperVWorkstation.Tests;

public sealed class CoreLogicTests
{
    [Theory]
    [InlineData("socks5://user1:pass1@198.51.100.10:1080", "198.51.100.10", 1080, "user1", "pass1")]
    [InlineData("socks5h://proxy.example.com:9050:alice:p@ss:with:colon", "proxy.example.com", 9050, "alice", "p@ss:with:colon")]
    [InlineData("10.20.30.40:1080", "10.20.30.40", 1080, "", "")]
    [InlineData("myhost.net:8080:bob", "myhost.net", 8080, "bob", "")]
    public void ProxyQuickParser_ParsesValidFormats(string input, string expectedHost, int expectedPort, string expectedUser, string expectedPass)
    {
        var parsed = ProxyQuickParser.TryParse(input);

        Assert.NotNull(parsed);
        Assert.Equal(expectedHost, parsed!.Server);
        Assert.Equal(expectedPort, parsed.Port);
        Assert.Equal(expectedUser, parsed.Username);
        Assert.Equal(expectedPass, parsed.Password);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-proxy")]
    [InlineData("host:99999")]
    [InlineData(":1080")]
    public void ProxyQuickParser_RejectsInvalidFormats(string input)
    {
        Assert.Null(ProxyQuickParser.TryParse(input));
    }

    [Theory]
    [InlineData("192.168.100.2", true)]
    [InlineData("192.168.100.11", true)]
    [InlineData("192.168.100.254", true)]
    [InlineData("192.168.100.1", false)]
    [InlineData("192.168.100.255", false)]
    [InlineData("192.168.1.11", false)]
    [InlineData("", false)]
    public void ValidateNatIp_EnforcesSubnetAndOctetRange(string ip, bool expectedValid)
    {
        var (ok, _) = ProxyQuickParser.ValidateNatIp(ip);
        Assert.Equal(expectedValid, ok);
    }

    [Fact]
    public void SuggestNextFreeNatIp_SkipsUsedOctets()
    {
        var used = new[] { "192.168.100.11", "192.168.100.12", "192.168.100.14" };
        var next = ProxyQuickParser.SuggestNextFreeNatIp(used, startOctet: 11);
        Assert.Equal("192.168.100.13", next);
    }

    [Theory]
    [InlineData(0, 0UL)]
    [InlineData(256, 62_500_000UL)]
    [InlineData(512, 125_000_000UL)]
    [InlineData(1024, 250_000_000UL)]
    [InlineData(2048, 500_000_000UL)]
    [InlineData(4096, 1_000_000_000UL)]
    public void VramUnitConversion_RoundTripsAccurately(int vramMb, ulong expectedUnits)
    {
        Assert.Equal(expectedUnits, ProxyQuickParser.CalculateVramUnits(vramMb));
        Assert.Equal(vramMb, ProxyQuickParser.CalculateVramMb(expectedUnits));
    }

    [Theory]
    [InlineData(0, 8192, 0UL)]
    [InlineData(512, 8192, 62_500_000UL)]
    [InlineData(1024, 8192, 125_000_000UL)]
    [InlineData(2048, 8192, 250_000_000UL)]
    [InlineData(4096, 8192, 500_000_000UL)]
    [InlineData(6144, 8192, 750_000_000UL)]
    [InlineData(8192, 8192, 1_000_000_000UL)]
    [InlineData(16384, 8192, 1_000_000_000UL)]
    public void VramUnitConversion_WithHostVram_ScalesAndClampsAccurately(int vramMb, int hostVramMb, ulong expectedUnits)
    {
        var units = ProxyQuickParser.CalculateVramUnits(vramMb, hostVramMb);
        Assert.Equal(expectedUnits, units);
        var expectedBackMb = Math.Min(vramMb, hostVramMb);
        Assert.Equal(expectedBackMb, ProxyQuickParser.CalculateVramMb(units, hostVramMb));
    }

    [Fact]
    public void ProxyConfigService_ReadsWritesAndCachesConfig()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hv_ws_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var profilesPath = Path.Combine(tempDir, "proxy-profiles.json");
            var examplePath = Path.Combine(tempDir, "proxy-profiles.example.json");
            var svc = new ProxyConfigService(profilesPath, examplePath);

            var added = svc.AddProfile("EU Fast", "198.51.100.5", 1080, "u1", "p1");
            Assert.Equal("proxy-1", added.Id);

            svc.EnsureVmAssignmentIp("Gaming-VM9", "192.168.100.19");

            // Fresh instance reads back exact JSON written by first instance
            var svc2 = new ProxyConfigService(profilesPath, examplePath);
            var cfg = svc2.LoadConfig();
            Assert.Single(cfg.Profiles);
            Assert.Equal("EU Fast", cfg.Profiles[0].Name);
            Assert.True(cfg.Assignments.ContainsKey("Gaming-VM9"));
            Assert.Equal("192.168.100.19", cfg.Assignments["Gaming-VM9"].Ip);

            // Priority check: live NAT IP overrides static config
            var liveResolved = svc2.ResolveVmIpAddress("Gaming-VM9", ["169.254.1.2", "192.168.100.55"], cfg);
            Assert.Equal("192.168.100.55", liveResolved);

            // Without live IP, uses proxy-profiles.json assignment
            var staticResolved = svc2.ResolveVmIpAddress("Gaming-VM9", null, cfg);
            Assert.Equal("192.168.100.19", staticResolved);

            // Without assignment, falls back to VM name suffix (Gaming-VM7, BM4, etc.)
            var suffixResolved = svc2.ResolveVmIpAddress("Gaming-VM7", null, cfg);
            Assert.Equal("192.168.100.17", suffixResolved);
            Assert.Equal("192.168.100.14", svc2.ResolveVmIpAddress("BM4", null, cfg));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HyperVWmiService_ExtractsRealizedVmGuidAndIgnoresSnapshots()
    {
        const string vmGuid = "11111111-2222-3333-4444-555555555555";
        const string snapGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var vms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [vmGuid] = "Gaming-VM1"
        };

        var realizedId = $@"Microsoft:{vmGuid}\83F8638B-8DCA-4152-9EDA-2CA8B33039B4";
        var snapshotId = $@"Microsoft:{snapGuid}\83F8638B-8DCA-4152-9EDA-2CA8B33039B4";
        var guestNetId = $@"Microsoft:GuestNetwork\{vmGuid}\ABCDEF01-2345-6789-ABCD-EF0123456789";

        Assert.Equal(vmGuid, HyperVWmiService.ExtractRealizedVmGuid(realizedId, vms));
        Assert.Null(HyperVWmiService.ExtractRealizedVmGuid(snapshotId, vms));
        Assert.Equal(vmGuid, HyperVWmiService.ExtractMatchingVmGuid(guestNetId, vms));
    }

    [Fact]
    public void ApplySnapshotsDiff_UpdatesInPlaceWithoutReplacingReferences()
    {
        var collection = new ObservableCollection<VmItemViewModel>();
        var vm1Snap = new VmSnapshot("Gaming-VM1", "guid-1", VmPowerState.Off, 4, 8, 1024, "192.168.100.11", true);
        var vm2Snap = new VmSnapshot("Gaming-VM2", "guid-2", VmPowerState.Off, 4, 8, 1024, "192.168.100.12", true);

        VmProxyState Direct(string n) => new(n, false, null, "Прямой", null, 0, false);

        VmConsoleViewModel.ApplySnapshotsDiff(collection, [vm1Snap, vm2Snap], Direct);
        Assert.Equal(2, collection.Count);

        var originalVm1Ref = collection[0];

        // Update VM1 state + add VM3 + remove VM2
        var vm1Running = vm1Snap with { State = VmPowerState.Running, IpAddress = "192.168.100.11" };
        var vm3Snap = new VmSnapshot("Gaming-VM3", "guid-3", VmPowerState.Off, 6, 16, 2048, "192.168.100.13", true);

        VmConsoleViewModel.ApplySnapshotsDiff(collection, [vm1Running, vm3Snap], Direct);

        Assert.Equal(2, collection.Count);
        Assert.Same(originalVm1Ref, collection[0]);
        Assert.Equal(VmPowerState.Running, collection[0].State);
        Assert.Equal("Gaming-VM3", collection[1].Name);
    }

    [Fact]
    public void EscapeSingleQuoted_DoublesSingleQuotesSafely()
    {
        Assert.Equal("O''Brien''s VM", PowerShellRunnerService.EscapeSingleQuoted("O'Brien's VM"));
    }

    [Fact]
    public void AllXamlWpfUiSymbolsAndAppearances_AreValidEnumMembers()
    {
        var usedSymbols = new[]
        {
            "Desktop24", "Wrench24", "Add24", "ArrowSync24", "Rename24",
            "Play24", "Stop24", "Video24", "Key24", "Settings24",
            "ShieldKeyhole24", "WindowConsole20", "Globe24", "Flash24",
            "Search24", "List24", "FolderOpen24", "Play16", "Rocket24",
            "Wand24", "Save24", "ClipboardPaste24", "Delete24",
            "ErrorCircle24", "CheckmarkCircle24"
        };

        foreach (var sym in usedSymbols)
        {
            Assert.True(Enum.TryParse<Wpf.Ui.Controls.SymbolRegular>(sym, out _), $"Invalid SymbolRegular: {sym}");
        }

        var usedAppearances = new[] { "Primary", "Secondary", "Success", "Danger", "Caution", "Transparent" };
        foreach (var app in usedAppearances)
        {
            Assert.True(Enum.TryParse<Wpf.Ui.Controls.ControlAppearance>(app, out _), $"Invalid ControlAppearance: {app}");
        }
    }

    [Fact]
    public void ProxyConfigService_AutoRepairsDuplicateProfileIdsOnLoad()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"hv_ws_dup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var profilesPath = Path.Combine(tempDir, "proxy-profiles.json");
            var examplePath = Path.Combine(tempDir, "proxy-profiles.example.json");
            File.WriteAllText(profilesPath, """
                {
                  "profiles": [
                    { "id": "proxy-2", "name": "First", "server": "1.1.1.1", "port": 1080 },
                    { "id": "proxy-2", "name": "Second", "server": "2.2.2.2", "port": 1080 }
                  ],
                  "assignments": {
                    "Gaming-VM1": { "enabled": true, "profileId": "proxy-2", "ip": "192.168.100.11" }
                  }
                }
                """);

            var svc = new ProxyConfigService(profilesPath, examplePath);
            var cfg = svc.LoadConfig();

            Assert.Equal(2, cfg.Profiles.Count);
            Assert.Equal("proxy-2", cfg.Profiles[0].Id);
            Assert.NotEqual(cfg.Profiles[0].Id, cfg.Profiles[1].Id);
            Assert.Equal("2.2.2.2", cfg.Profiles[1].Server);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PowerShellScriptsWithNonAscii_MustHaveUtf8BomForWindowsPowerShell51()
    {
        var repoRoot = PathResolver.FindRepoRoot(AppContext.BaseDirectory);
        var scriptsDir = Path.Combine(repoRoot, "scripts");
        Assert.True(Directory.Exists(scriptsDir), $"Scripts dir not found at {scriptsDir}");

        foreach (var file in Directory.EnumerateFiles(scriptsDir, "*.ps1", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            var hasNonAscii = bytes.Any(b => b >= 0x80);
            if (!hasNonAscii) continue;

            var hasUtf8Bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            Assert.True(hasUtf8Bom, $"PowerShell 5.1 script contains non-ASCII text without UTF-8 BOM: {file}");
        }
    }
}
