using System.Net;
using Saturn.Core.Crypto;
using Saturn.Core.Models;
using Saturn.Core.Platform;
using Saturn.Core.State;
using Saturn.Platform.Mac;
using Xunit;

namespace Saturn.Mac.Tests;

public class MacPlatformTests
{
    private sealed class InMemoryKeychain : IMacKeychainStore
    {
        public Dictionary<string, string> Items { get; } = new();
        public int SetCount { get; private set; }
        public Func<string, string, string?>? GetOverride { get; set; }
        public Action<string, string, string>? SetOverride { get; set; }

        public void SetPassword(string service, string account, string secret)
        {
            SetCount++;
            SetOverride?.Invoke(service, account, secret);
            Items[$"{service}:{account}"] = secret;
        }

        public string? GetPassword(string service, string account)
        {
            if (GetOverride != null) return GetOverride(service, account);
            return Items.TryGetValue($"{service}:{account}", out var val) ? val : null;
        }
    }

    private sealed class FakeMacExec : IMacCommandExecutor
    {
        public List<(string Command, int TimeoutMs, string? StdIn)> Calls { get; } = [];
        public List<string> Commands { get; } = [];
        public Func<string, IReadOnlyList<string>, (int, string)> Handler { get; set; } = (_, _) => (0, "");

        public (int ExitCode, string StdOut) Run(string fileName, IReadOnlyList<string> args) =>
            Run(fileName, args, 5000);

        public (int ExitCode, string StdOut) Run(string fileName, IReadOnlyList<string> args, int timeoutMs)
        {
            var cmd = $"{fileName} {string.Join(' ', args)}";
            Commands.Add(cmd);
            Calls.Add((cmd, timeoutMs, null));
            return Handler(fileName, args);
        }

        public (int ExitCode, string StdOut) RunWithInput(string fileName, IReadOnlyList<string> args, string stdin, int timeoutMs = 5000)
        {
            var cmd = $"{fileName} {string.Join(' ', args)}";
            Commands.Add(cmd);
            Calls.Add((cmd, timeoutMs, stdin));
            return Handler(fileName, args);
        }
    }

    [Fact]
    public void MacSecretProtector_RoundTripsAesGcmAndReadsLegacyPlain1()
    {
        using var protector = new MacSecretProtector(new InMemoryKeychain());
        var encrypted = protector.Protect("super-secret-vpn-pass");
        Assert.StartsWith(MacSecretProtector.Prefix, encrypted);
        Assert.DoesNotContain("super-secret", encrypted);
        Assert.Equal("super-secret-vpn-pass", protector.Unprotect(encrypted));
        Assert.False(protector.HasUnprotectFailures);

        var legacy = "plain1:" + Convert.ToBase64String("old-pass"u8.ToArray());
        Assert.Equal("old-pass", protector.Unprotect(legacy));
    }

    [Fact]
    public void MacSecretProtector_UnprotectFailure_PreservesRecordsAndKeychain_AndProtectFailsClosed()
    {
        using var alice = new MacSecretProtector(new InMemoryKeychain());
        var encrypted = alice.Protect("top-secret");

        var emptyKeychain = new InMemoryKeychain();
        using var missingKeyProtector = new MacSecretProtector(emptyKeychain);
        var preservedMissing = missingKeyProtector.Unprotect(encrypted);
        Assert.Equal(encrypted, preservedMissing);
        Assert.Equal(encrypted, missingKeyProtector.Protect(preservedMissing));
        Assert.True(missingKeyProtector.HasUnprotectFailures);
        Assert.Equal(1, missingKeyProtector.UndecryptableCount);
        Assert.Equal(0, emptyKeychain.SetCount);
        Assert.Empty(emptyKeychain.Items);

        var failingKeychain = new InMemoryKeychain
        {
            GetOverride = (_, _) => throw new InvalidOperationException("Keychain locked"),
        };
        using var lockedProtector = new MacSecretProtector(failingKeychain);
        var preservedLocked = lockedProtector.Unprotect(encrypted);
        Assert.Equal(encrypted, preservedLocked);
        Assert.Equal(encrypted, lockedProtector.Protect(preservedLocked));
        Assert.True(lockedProtector.HasUnprotectFailures);
        Assert.Throws<InvalidOperationException>(() => lockedProtector.Protect("new-secret"));
        Assert.Equal(0, failingKeychain.SetCount);

        const string malformedMac = "mac1:not-valid-base64!!!";
        const string malformedPlain = "plain1:not-valid-base64!!!";
        Assert.Equal(malformedMac, alice.Unprotect(malformedMac));
        Assert.Equal(malformedMac, alice.Protect(malformedMac));
        Assert.Equal(malformedPlain, alice.Unprotect(malformedPlain));
        Assert.Equal(malformedPlain, alice.Protect(malformedPlain));
        Assert.Equal(2, alice.UndecryptableCount);
    }

    [Fact]
    public void AppState_And_MacSecretBackup_PreserveUndecryptableSecretsAcrossSavesAndMultipleLaunches()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"saturn-secrets-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppPaths(tempRoot, Path.Combine(tempRoot, "engine"));
            paths.EnsureRoot();

            var aliceKeychain = new InMemoryKeychain();
            var (priv, pub) = Ed25519.GenerateKeyPair();
            const string enroll = "grant-token-123";
            const string subUrl = "https://vpn.example.com/s/secret-sub";
            const string routerPass = "router-pass-456";

            using (var alice = new MacSecretProtector(aliceKeychain))
            {
                var state = new AppState(paths, alice);
                state.Settings.RouterPassword = routerPass;
                state.SaveSettings();
                state.AddProfile(new Profile
                {
                    Name = "Alpha",
                    Endpoint = new EndpointConfig
                    {
                        Hostname = "vpn.example.com",
                        Addresses = ["1.2.3.4:443"],
                        DevicePrivateKey = priv,
                        DevicePublicKey = pub,
                        EnrollGrant = enroll,
                        SubscriptionUrl = subUrl,
                    },
                });
            }

            // Launch 1 with locked Keychain: backup created, AppState saves without wiping mac1: records.
            var lockedKeychain = new InMemoryKeychain
            {
                GetOverride = (_, _) => throw new InvalidOperationException("Keychain locked"),
            };
            var (backup1, pre1) = MacSecretBackup.CapturePreLoadBackup(paths.ProfilesFile);
            using (var locked = new MacSecretProtector(lockedKeychain))
            {
                var lockedState = new AppState(paths, locked);
                Assert.True(locked.HasUnprotectFailures);
                Assert.StartsWith(MacSecretProtector.Prefix, lockedState.Profiles[0].Endpoint.DevicePrivateKey);
                lockedState.SaveProfiles();
                lockedState.SaveSettings();
                MacSecretBackup.FinalizePreLoadBackup(backup1, pre1, locked.HasUnprotectFailures, locked.DecryptedCount);
            }
            Assert.NotNull(backup1);
            Assert.True(File.Exists(backup1));
            var originalBackupBytes = File.ReadAllBytes(backup1!);

            // Launch 2 with still-locked Keychain (or zero decrypted records): backup is NOT overwritten or deleted.
            File.WriteAllText(paths.ProfilesFile, File.ReadAllText(paths.ProfilesFile) + "\n");
            var (backup2, pre2) = MacSecretBackup.CapturePreLoadBackup(paths.ProfilesFile);
            Assert.True(pre2);
            Assert.Equal(originalBackupBytes, File.ReadAllBytes(backup2!));
            MacSecretBackup.FinalizePreLoadBackup(backup2, pre2, hasUnprotectFailures: false, decryptedCount: 0);
            Assert.True(File.Exists(backup2));

            // Launch 3 with unlocked Keychain: all secrets decrypt cleanly, and pre-existing backup is cleaned up.
            var (backup3, pre3) = MacSecretBackup.CapturePreLoadBackup(paths.ProfilesFile);
            using (var unlocked = new MacSecretProtector(aliceKeychain))
            {
                var recovered = new AppState(paths, unlocked);
                Assert.False(unlocked.HasUnprotectFailures);
                Assert.True(unlocked.DecryptedCount > 0);
                Assert.Equal(routerPass, recovered.Settings.RouterPassword);
                Assert.Single(recovered.Profiles);
                Assert.Equal(priv, recovered.Profiles[0].Endpoint.DevicePrivateKey);
                Assert.Equal(enroll, recovered.Profiles[0].Endpoint.EnrollGrant);
                Assert.Equal(subUrl, recovered.Profiles[0].Endpoint.SubscriptionUrl);
                MacSecretBackup.FinalizePreLoadBackup(backup3, pre3, unlocked.HasUnprotectFailures, unlocked.DecryptedCount);
            }
            Assert.False(File.Exists(backup3));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SecurityCliKeychainStore_ElevatedTargetsUserKeychain_AndRejectsSystemKeychainFallback()
    {
        var exec = new FakeMacExec
        {
            Handler = (file, args) =>
            {
                if (file == "/bin/launchctl" && args.Contains("find-generic-password"))
                    return (0, "bWFzdGVyLWtleQ==\n");
                return (0, "");
            }
        };

        var store = new SecurityCliKeychainStore(
            exec,
            forceSupported: true,
            forceElevated: true,
            resolveUserKeychain: () => "/Users/alice/Library/Keychains/login.keychain-db",
            resolveUserUid: () => 501);

        var val = store.GetPassword("org.saturn.ui.vault", "master-key");
        Assert.Equal("bWFzdGVyLWtleQ==", val);
        Assert.Single(exec.Calls);
        Assert.Contains("/bin/launchctl asuser 501 /usr/bin/security find-generic-password", exec.Calls[0].Command);
        Assert.Contains("/Users/alice/Library/Keychains/login.keychain-db", exec.Calls[0].Command);

        store.SetPassword("org.saturn.ui.vault", "master-key", "secret123");
        Assert.Contains("/bin/launchctl asuser 501 /usr/bin/security -i", exec.Calls[1].Command);
        Assert.Contains("/Users/alice/Library/Keychains/login.keychain-db", exec.Calls[1].StdIn);

        var notFoundExec = new FakeMacExec { Handler = (_, _) => (44, "") };
        var notFoundStore = new SecurityCliKeychainStore(notFoundExec, true, true, () => "/Users/alice/login.keychain-db", () => 501);
        Assert.Null(notFoundStore.GetPassword("s", "a"));

        var errorExec = new FakeMacExec { Handler = (_, _) => (36, "") };
        var errorStore = new SecurityCliKeychainStore(errorExec, true, true, () => "/Users/alice/login.keychain-db", () => 501);
        Assert.Throws<InvalidOperationException>(() => errorStore.GetPassword("s", "a"));

        var rootOnlyStore = new SecurityCliKeychainStore(exec, true, true, () => null, () => null);
        Assert.Throws<InvalidOperationException>(() => rootOnlyStore.GetPassword("s", "a"));
        Assert.Throws<InvalidOperationException>(() => rootOnlyStore.SetPassword("s", "a", "b"));
    }

    [Fact]
    public void MacPrivilegeService_RelaunchElevated_UsesInteractiveTimeoutAndUserContext()
    {
        var exec = new FakeMacExec();
        var service = new MacPrivilegeService(
            exec,
            forceSupported: true,
            isElevated: () => false,
            getUid: () => 501,
            getExecutablePath: () => "/Applications/Saturn.app/Contents/MacOS/SaturnMac",
            getSaturnHome: () => "/Users/alice/Library/Application Support/Saturn",
            getUserHome: () => "/Users/alice",
            getUserKeychain: () => "/Users/alice/Library/Keychains/login.keychain-db");

        var ok = service.RelaunchElevated("--elevated --connect-profile \"abc\" --mode tun");
        Assert.True(ok);
        Assert.Single(exec.Calls);
        var call = exec.Calls[0];
        Assert.StartsWith("/usr/bin/osascript ", call.Command);
        Assert.True(call.TimeoutMs >= 120_000);
        Assert.Contains("SATURN_HOME=", call.Command);
        Assert.Contains("SATURN_USER_HOME=", call.Command);
        Assert.Contains("SATURN_USER_UID=501", call.Command);
        Assert.Contains("SATURN_KEYCHAIN=", call.Command);
        Assert.Contains("with administrator privileges", call.Command);
    }

    [Fact]
    public void MacSystemProxy_ParsesServices_Enables_And_Restores_IncludingBypassDomains()
    {
        var exec = new FakeMacExec
        {
            Handler = (_, args) =>
            {
                if (args[0] == "-listallnetworkservices")
                    return (0, "An asterisk (*) denotes that a network service is disabled.\nWi-Fi\n*Bluetooth PAN\nEthernet\n");
                if (args[0] == "-getwebproxy")
                    return (0, "Enabled: Yes\nServer: 10.0.0.2\nPort: 8080\n");
                if (args[0] == "-getsecurewebproxy" || args[0] == "-getsocksfirewallproxy")
                    return (0, "Enabled: No\nServer: \nPort: 0\n");
                if (args[0] == "-getproxybypassdomains")
                    return (0, args[1] == "Wi-Fi" ? "corp.local\n*.internal\n" : "There aren't any bypass domains set on Ethernet.\n");
                return (0, "");
            }
        };

        var proxy = new MacSystemProxy(exec, forceSupported: true);
        var services = proxy.ListNetworkServices();
        Assert.Equal(["Wi-Fi", "Ethernet"], services);

        var snap = proxy.Capture();
        Assert.True(snap.Existed);
        Assert.NotNull(snap.NativeState);

        proxy.Enable("127.0.0.1:10808");
        Assert.Contains(exec.Commands, c => c.Contains("-setwebproxy Wi-Fi 127.0.0.1 10808"));
        Assert.Contains(exec.Commands, c => c.Contains("-setsocksfirewallproxystate Ethernet on"));

        proxy.Restore(snap);
        Assert.Contains(exec.Commands, c => c.Contains("-setwebproxy Wi-Fi 10.0.0.2 8080"));
        Assert.Contains(exec.Commands, c => c.Contains("-setwebproxystate Wi-Fi on"));
        Assert.Contains(exec.Commands, c => c.Contains("-setsocksfirewallproxystate Wi-Fi off"));
        Assert.Contains(exec.Commands, c => c.Contains("-setproxybypassdomains Wi-Fi corp.local *.internal"));
        Assert.Contains(exec.Commands, c => c.Contains("-setproxybypassdomains Ethernet Empty"));
    }

    [Fact]
    public void MacStartupService_CreatesAndRemovesLaunchAgentPlist_AndHandlesRootSafely()
    {
        var tempPlist = Path.Combine(Path.GetTempPath(), $"saturn-mac-{Guid.NewGuid():N}.plist");
        var tempUserHome = Path.Combine(Path.GetTempPath(), $"saturn-user-{Guid.NewGuid():N}");
        try
        {
            var startup = new MacStartupService(tempPlist, "/Applications/Saturn.app/Contents/MacOS/SaturnMac");
            Assert.False(startup.IsEnabled());

            startup.SetEnabled(true);
            Assert.True(startup.IsEnabled());
            var xml = File.ReadAllText(tempPlist);
            Assert.Contains("org.saturn.ui", xml);
            Assert.Contains("--autostart", xml);

            startup.SetEnabled(false);
            Assert.False(startup.IsEnabled());

            var rootNoUser = new MacStartupService(
                plistPath: null,
                executablePath: "/Applications/Saturn.app/Contents/MacOS/SaturnMac",
                isElevated: () => true,
                resolveUserHome: () => "/var/root",
                resolveUserUid: () => null);
            Assert.False(rootNoUser.IsEnabled());
            Assert.Throws<InvalidOperationException>(() => rootNoUser.SetEnabled(true));

            var rootWithUser = new MacStartupService(
                plistPath: null,
                executablePath: "/Applications/Saturn.app/Contents/MacOS/SaturnMac",
                isElevated: () => true,
                resolveUserHome: () => tempUserHome,
                resolveUserUid: () => 501);
            rootWithUser.SetEnabled(true);
            Assert.True(rootWithUser.IsEnabled());
            Assert.StartsWith(tempUserHome, rootWithUser.PlistPath);
            rootWithUser.SetEnabled(false);
            Assert.False(rootWithUser.IsEnabled());
        }
        finally
        {
            if (File.Exists(tempPlist)) File.Delete(tempPlist);
            if (Directory.Exists(tempUserHome)) Directory.Delete(tempUserHome, recursive: true);
        }
    }

    [Fact]
    public void MacHelpers_ParseLsofLocalPortOnly_AndDiscoverActiveUtunCounters()
    {
        Assert.Equal("Google Chrome", MacProcessResolver.ParseLsofCommandLine("p1234\ncGoogle Chrome\nf10\n"));
        Assert.Equal("Safari", MacProcessResolver.ParseLsofCommandLine("p42\ncSaturnMac\np99\ncSafari\n", excludePid: 42));
        Assert.Null(MacProcessResolver.ParseLsofCommandLine("p42\ncSaturnMac\n", excludePid: 42));

        const string lsofWithRemoteCollision = """
            p77
            cRemoteApp
            n127.0.0.1:9999->10.0.0.5:54321
            p99
            cFirefox
            n127.0.0.1:54321->127.0.0.1:10808
            """;
        var resolver = new MacProcessResolver(
            new FakeMacExec { Handler = (_, _) => (0, lsofWithRemoteCollision) },
            forceSupported: true);
        Assert.Equal("Firefox", resolver.GetProcessName(new IPEndPoint(IPAddress.Loopback, 54321), 10808));
        Assert.Null(MacProcessResolver.ParseLsofCommandLine(lsofWithRemoteCollision, excludePid: 99, localPort: 54321, remotePort: 10808));

        const string netstat11 = """
            Name  Mtu   Network       Address            Ipkts Ierrs     Ibytes    Opkts Oerrs     Obytes  Coll
            utun3 1500  <Link#18>     utun3                 12     0       4096       10     0       2048     0
            """;
        var c11 = MacTrafficMeter.ParseNetstatCounters(netstat11, "utun3");
        Assert.Equal(4096, c11.Received);
        Assert.Equal(2048, c11.Sent);

        const string netstat10 = """
            Name  Mtu   Network       Ipkts Ierrs     Ibytes    Opkts Oerrs     Obytes  Coll
            utun4 1350  <Link#20>        24     0       8192       15     0       1024     0
            """;
        var c10 = MacTrafficMeter.ParseNetstatCounters(netstat10, "utun4");
        Assert.Equal(8192, c10.Received);
        Assert.Equal(1024, c10.Sent);

        const string netstatAll = """
            Name  Mtu   Network       Address            Ipkts Ierrs     Ibytes    Opkts Oerrs     Obytes  Coll
            lo0   16384 <Link#1>      lo0                 1000     0     500000     1000     0     500000     0
            utun0 1380  <Link#15>     utun0                  0     0          0        0     0          0     0
            utun0 1380  fe80::1%utun0 fe80::1%utun0          0     0          0        0     0          0     0
            utun3 1350  <Link#18>     utun3                 12     0       4096       10     0       2048     0
            utun3 1350  10.8/24       10.8.0.2              12     0       4096       10     0       2048     0
            """;
        var meter = new MacTrafficMeter(
            new FakeMacExec { Handler = (_, _) => (0, netstatAll) },
            forceSupported: true);
        var autoCounters = meter.Read("Saturn");
        Assert.Equal(4096, autoCounters.Received);
        Assert.Equal(2048, autoCounters.Sent);
    }

    [Fact]
    public void MacEnginePlatform_UsesExpectedMacBinaryName()
    {
        var platform = new MacEnginePlatform();
        Assert.Equal("saturn-client", platform.ExecutableName);
        Assert.Equal("macos-universal", platform.DownloadAssetMarker);
        Assert.Empty(platform.RuntimeFiles);
    }
}
