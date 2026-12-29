using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using Saturn.Core.Platform;

namespace Saturn.Platform.Mac;

public sealed class MacPrivilegeService : IPrivilegeService
{
    public const int ElevationPromptTimeoutMs = 120_000;

    private readonly IMacCommandExecutor _exec;
    private readonly bool _forceSupported;
    private readonly Func<bool> _isElevated;
    private readonly Func<uint> _getUid;
    private readonly Func<string?> _getExecutablePath;
    private readonly Func<string> _getSaturnHome;
    private readonly Func<string?> _getUserHome;
    private readonly Func<string?> _getUserKeychain;

    public MacPrivilegeService() : this(null) { }

    internal MacPrivilegeService(
        IMacCommandExecutor? executor = null,
        bool? forceSupported = null,
        Func<bool>? isElevated = null,
        Func<uint>? getUid = null,
        Func<string?>? getExecutablePath = null,
        Func<string>? getSaturnHome = null,
        Func<string?>? getUserHome = null,
        Func<string?>? getUserKeychain = null)
    {
        _exec = executor ?? new DefaultMacCommandExecutor();
        _forceSupported = forceSupported ?? OperatingSystem.IsMacOS();
        _isElevated = isElevated ?? (() => MacUserContext.IsElevated);
        _getUid = getUid ?? MacUserContext.GetRealUid;
        _getExecutablePath = getExecutablePath ?? (() => Environment.ProcessPath);
        _getSaturnHome = getSaturnHome ?? (() => MacAppPaths.CreateDefault().Root);
        _getUserHome = getUserHome ?? (() => MacUserContext.ResolveUserHome(isElevated: false));
        _getUserKeychain = getUserKeychain ?? (() => MacUserContext.ResolveUserKeychainPath(
            _getUserHome(), _exec, isElevated: false));
    }

    public bool IsElevated
    {
        get
        {
            if (!_forceSupported) return false;
            try { return _isElevated(); } catch { return false; }
        }
    }

    public bool IsElevationSupported => _forceSupported;
    public string ExecutablePath => _getExecutablePath() ?? "";

    public bool RelaunchElevated(string arguments)
    {
        var exe = ExecutablePath;
        if (!_forceSupported || string.IsNullOrWhiteSpace(exe)) return false;

        var saturnHome = _getSaturnHome();
        var userHome = _getUserHome();
        var uid = _getUid();
        var keychainPath = _getUserKeychain();

        var shellParts = new List<string>
        {
            $"SATURN_HOME={PosixQuote(saturnHome)}",
        };
        if (!string.IsNullOrWhiteSpace(userHome))
            shellParts.Add($"SATURN_USER_HOME={PosixQuote(userHome)}");
        if (uid != 0)
            shellParts.Add($"SATURN_USER_UID={uid}");
        if (!string.IsNullOrWhiteSpace(keychainPath))
            shellParts.Add($"SATURN_KEYCHAIN={PosixQuote(keychainPath)}");
        shellParts.Add(PosixQuote(exe));
        foreach (var arg in SplitArguments(arguments))
            shellParts.Add(PosixQuote(arg));

        var shellCmd = string.Join(' ', shellParts) + " >/dev/null 2>&1 &";
        var escapedForAppleScript = shellCmd.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var (code, _) = _exec.Run("/usr/bin/osascript",
            ["-e", $"do shell script \"{escapedForAppleScript}\" with administrator privileges"],
            ElevationPromptTimeoutMs);
        return code == 0;
    }

    private static string PosixQuote(string value) =>
        "'" + value.Replace("'", "'\\''") + "'";

    private static IEnumerable<string> SplitArguments(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) yield break;
        var current = new System.Text.StringBuilder();
        var inQuote = false;
        var quoteChar = '\0';
        for (var i = 0; i < arguments.Length; i++)
        {
            var c = arguments[i];
            if (inQuote)
            {
                if (c == quoteChar) inQuote = false;
                else current.Append(c);
            }
            else if (c is '"' or '\'')
            {
                inQuote = true;
                quoteChar = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0) yield return current.ToString();
    }
}

/// <summary>Manages a user LaunchAgent plist for launch-at-login on macOS.</summary>
public sealed class MacStartupService : IStartupService
{
    public const string Label = "org.saturn.ui";
    private readonly string? _plistPath;
    private readonly string _executablePath;
    private readonly bool _explicitPath;
    private readonly Func<bool> _isElevated;
    private readonly Func<uint?> _resolveUserUid;

    public MacStartupService(string? plistPath = null, string? executablePath = null)
        : this(plistPath, executablePath, isElevated: null, resolveUserHome: null, resolveUserUid: null)
    {
    }

    internal MacStartupService(
        string? plistPath,
        string? executablePath,
        Func<bool>? isElevated,
        Func<string?>? resolveUserHome,
        Func<uint?>? resolveUserUid)
    {
        _isElevated = isElevated ?? (() => MacUserContext.IsElevated);
        _resolveUserUid = resolveUserUid ?? (() => MacUserContext.ResolveUserUid(_isElevated()));
        _explicitPath = plistPath != null;
        if (plistPath != null)
        {
            _plistPath = plistPath;
        }
        else
        {
            var userHome = resolveUserHome != null
                ? resolveUserHome()
                : MacUserContext.ResolveUserHome(_isElevated());
            _plistPath = !string.IsNullOrWhiteSpace(userHome) && (!_isElevated() || !IsRootHome(userHome))
                ? Path.Combine(userHome, "Library", "LaunchAgents", $"{Label}.plist")
                : null;
        }
        _executablePath = executablePath ?? Environment.ProcessPath ?? "/Applications/Saturn.app/Contents/MacOS/SaturnMac";
    }

    private static bool IsRootHome(string home)
    {
        var trimmed = home.TrimEnd('/', '\\');
        return trimmed.Equals("/var/root", StringComparison.Ordinal) ||
               trimmed.Equals("/root", StringComparison.Ordinal);
    }

    private static bool IsRootLaunchAgentPath(string path) =>
        path.StartsWith("/var/root/", StringComparison.Ordinal) ||
        path.StartsWith("/var/root\\", StringComparison.Ordinal) ||
        path.StartsWith("/root/", StringComparison.Ordinal) ||
        path.StartsWith("/root\\", StringComparison.Ordinal);

    public bool IsSupported => _explicitPath || _plistPath != null;
    public string PlistPath => _plistPath ?? "";

    public bool IsEnabled()
    {
        if (string.IsNullOrWhiteSpace(_plistPath)) return false;
        if (!_explicitPath && _isElevated() && IsRootLaunchAgentPath(_plistPath))
            return false;
        return File.Exists(_plistPath);
    }

    public void SetEnabled(bool enabled)
    {
        if (string.IsNullOrWhiteSpace(_plistPath) ||
            (!_explicitPath && _isElevated() && IsRootLaunchAgentPath(_plistPath)))
        {
            throw new InvalidOperationException(
                "Cannot modify user LaunchAgent while running as root without a user home directory.");
        }

        if (!enabled)
        {
            if (File.Exists(_plistPath)) File.Delete(_plistPath);
            return;
        }
        var dir = Path.GetDirectoryName(_plistPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_plistPath, BuildLaunchAgentPlist(_executablePath));
        if (_isElevated() && _resolveUserUid() is uint uid and > 0)
        {
            if (!string.IsNullOrEmpty(dir)) MacUserContext.TryRestoreOwnership(dir, uid);
            MacUserContext.TryRestoreOwnership(_plistPath, uid);
        }
    }

    public static string BuildLaunchAgentPlist(string executablePath)
    {
        var escaped = SecurityElement.Escape(executablePath) ?? executablePath;
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>{Label}</string>
                <key>ProgramArguments</key>
                <array>
                    <string>{escaped}</string>
                    <string>--autostart</string>
                </array>
                <key>RunAtLoad</key>
                <true/>
                <key>ProcessType</key>
                <string>Interactive</string>
            </dict>
            </plist>
            """;
    }
}

/// <summary>Reports <c>saturn://</c> URL scheme registration (configured via <c>CFBundleURLTypes</c> in Info.plist).</summary>
public sealed class MacProtocolService : IUrlProtocolService
{
    public bool IsSupported => OperatingSystem.IsMacOS();
    public bool IsRegistered() => OperatingSystem.IsMacOS();
    public void Register() { }
    public void Unregister() { }
}

/// <summary>Resolves local client PIDs on macOS using <c>lsof</c> (best-effort).</summary>
public sealed class MacProcessResolver : IProcessResolver
{
    private readonly IMacCommandExecutor _exec;
    private readonly bool _forceSupported;

    public MacProcessResolver() : this(null) { }

    internal MacProcessResolver(IMacCommandExecutor? executor = null, bool? forceSupported = null)
    {
        _exec = executor ?? new DefaultMacCommandExecutor();
        _forceSupported = forceSupported ?? OperatingSystem.IsMacOS();
    }

    public string? GetProcessName(IPEndPoint client, int listenerPort)
    {
        if (!_forceSupported) return null;
        var (code, output) = _exec.Run("/usr/sbin/lsof",
            ["-nP", $"-iTCP:{client.Port}", "-sTCP:ESTABLISHED", "-F", "pcn"]);
        if (code != 0) return null;
        return ParseLsofCommandLine(
            output,
            Environment.ProcessId,
            client.Port,
            listenerPort > 0 ? listenerPort : null);
    }

    public static string? ParseLsofCommandLine(
        string output,
        int? excludePid = null,
        int? localPort = null,
        int? remotePort = null)
    {
        int? currentPid = null;
        string? currentCmd = null;
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length < 2) continue;
            if (line[0] == 'p' && int.TryParse(line[1..].Trim(), out var pid))
            {
                currentPid = pid;
                currentCmd = null;
                continue;
            }
            if (line[0] == 'c')
            {
                if (excludePid.HasValue && currentPid == excludePid.Value) continue;
                var name = line[1..].Trim();
                if (name.Length == 0) continue;
                currentCmd = name;
                if (!localPort.HasValue)
                    return currentCmd;
                continue;
            }
            if (line[0] == 'n' && localPort.HasValue)
            {
                if (excludePid.HasValue && currentPid == excludePid.Value) continue;
                if (string.IsNullOrEmpty(currentCmd)) continue;
                if (MatchesLsofEndpoint(line[1..].Trim(), localPort.Value, remotePort))
                    return currentCmd;
            }
        }
        return null;
    }

    private static bool MatchesLsofEndpoint(string endpointSpec, int localPort, int? remotePort)
    {
        if (string.IsNullOrWhiteSpace(endpointSpec)) return false;
        var arrowIdx = endpointSpec.IndexOf("->", StringComparison.Ordinal);
        var localPart = arrowIdx >= 0 ? endpointSpec[..arrowIdx].Trim() : endpointSpec;
        if (!HasPort(localPart, localPort))
            return false;

        if (remotePort is > 0 && arrowIdx >= 0)
        {
            var remotePart = endpointSpec[(arrowIdx + 2)..].Trim();
            if (!HasPort(remotePart, remotePort.Value))
                return false;
        }
        return true;
    }

    private static bool HasPort(string hostPort, int port)
    {
        var colonIdx = hostPort.LastIndexOf(':');
        if (colonIdx < 0 || colonIdx + 1 >= hostPort.Length) return false;
        return int.TryParse(hostPort[(colonIdx + 1)..], out var parsed) && parsed == port;
    }
}

/// <summary>Reads interface byte counters on macOS via <c>netstat -ibn</c>.</summary>
public sealed class MacTrafficMeter : ITrafficMeter
{
    private readonly IMacCommandExecutor _exec;
    private readonly bool _forceSupported;

    public MacTrafficMeter() : this(null) { }

    internal MacTrafficMeter(IMacCommandExecutor? executor = null, bool? forceSupported = null)
    {
        _exec = executor ?? new DefaultMacCommandExecutor();
        _forceSupported = forceSupported ?? OperatingSystem.IsMacOS();
    }

    public AdapterCounters Read(string adapterName)
    {
        if (!_forceSupported) return default;
        if (IsConcreteUtunName(adapterName))
        {
            var (code, output) = _exec.Run("/usr/sbin/netstat", ["-ibn", "-I", adapterName.Trim()]);
            if (code != 0) return default;
            return ParseNetstatCounters(output, adapterName.Trim());
        }

        var (allCode, allOutput) = _exec.Run("/usr/sbin/netstat", ["-ibn"]);
        if (allCode != 0) return default;
        return ParseActiveUtunCounters(allOutput);
    }

    private static bool IsConcreteUtunName(string? adapterName)
    {
        if (string.IsNullOrWhiteSpace(adapterName)) return false;
        var trimmed = adapterName.Trim();
        if (!trimmed.StartsWith("utun", StringComparison.OrdinalIgnoreCase) || trimmed.Length <= 4)
            return false;
        for (var i = 4; i < trimmed.Length; i++)
        {
            if (!char.IsDigit(trimmed[i])) return false;
        }
        return true;
    }

    public static AdapterCounters ParseActiveUtunCounters(string output)
    {
        var candidates = new Dictionary<string, (AdapterCounters Counters, bool HasRoutableIp, int Unit)>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var cols = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 10 || !IsConcreteUtunName(cols[0])) continue;

            var name = cols[0];
            var unit = int.TryParse(name.AsSpan(4), out var parsedUnit) ? parsedUnit : -1;
            var network = cols[2];
            var isLinkRow = network.StartsWith("<Link#", StringComparison.OrdinalIgnoreCase);
            var address = cols.Length >= 11 ? cols[3] : (isLinkRow ? "" : cols[3]);
            var routableIp = !isLinkRow && IsRoutableAddressOrNetwork(network, address);

            var (inIdx, outIdx) = cols.Length == 10 ? (5, 8) : (6, 9);
            var parsedCounters = long.TryParse(cols[inIdx], out var ibytes) && long.TryParse(cols[outIdx], out var obytes)
                ? new AdapterCounters(ibytes, obytes)
                : default;

            if (!candidates.TryGetValue(name, out var existing))
            {
                candidates[name] = (parsedCounters, routableIp, unit);
            }
            else
            {
                var updatedCounters = isLinkRow || (existing.Counters.Received == 0 && existing.Counters.Sent == 0)
                    ? parsedCounters
                    : existing.Counters;
                candidates[name] = (updatedCounters, existing.HasRoutableIp || routableIp, unit);
            }
        }

        if (candidates.Count == 0) return default;

        return candidates.Values
            .OrderByDescending(c => c.HasRoutableIp)
            .ThenByDescending(c => c.Counters.Received + c.Counters.Sent > 0)
            .ThenByDescending(c => c.Counters.Received + c.Counters.Sent)
            .ThenByDescending(c => c.Unit)
            .First()
            .Counters;
    }

    private static bool IsRoutableAddressOrNetwork(string network, string address)
    {
        if (network.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase) ||
            address.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IPAddress.TryParse(address, out var addr))
            return !addr.IsIPv6LinkLocal;

        var slash = network.IndexOf('/');
        var prefixIp = slash > 0 ? network[..slash] : network;
        if (IPAddress.TryParse(prefixIp, out var netAddr))
            return !netAddr.IsIPv6LinkLocal;

        return !string.IsNullOrWhiteSpace(network) && char.IsDigit(network[0]);
    }

    public static AdapterCounters ParseNetstatCounters(string output, string adapterName)
    {
        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var cols = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 10 || !cols[0].Equals(adapterName, StringComparison.OrdinalIgnoreCase)) continue;
            var (inIdx, outIdx) = cols.Length == 10 ? (5, 8) : (6, 9);
            if (long.TryParse(cols[inIdx], out var ibytes) && long.TryParse(cols[outIdx], out var obytes))
                return new AdapterCounters(ibytes, obytes);
        }
        return default;
    }
}
