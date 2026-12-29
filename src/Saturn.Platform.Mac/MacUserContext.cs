using System.Runtime.InteropServices;

namespace Saturn.Platform.Mac;

internal static class MacUserContext
{
    public static bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsMacOS()) return false;
            try { return geteuid() == 0; } catch { return false; }
        }
    }

    public static uint GetRealUid()
    {
        if (!OperatingSystem.IsMacOS()) return 0;
        try { return getuid(); } catch { return 0; }
    }

    public static string? ResolveUserHome(bool isElevated, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        var explicitUserHome = getEnv("SATURN_USER_HOME");
        if (!string.IsNullOrWhiteSpace(explicitUserHome))
            return explicitUserHome.Trim();

        var saturnHome = getEnv("SATURN_HOME");
        if (!string.IsNullOrWhiteSpace(saturnHome))
        {
            var trimmed = saturnHome.TrimEnd('/', '\\');
            const string suffix = "/Library/Application Support/Saturn";
            if (trimmed.EndsWith(suffix, StringComparison.Ordinal))
            {
                var inferred = trimmed[..^suffix.Length];
                if (!string.IsNullOrWhiteSpace(inferred))
                    return inferred;
            }
        }

        var sudoUser = getEnv("SUDO_USER");
        if (isElevated && !string.IsNullOrWhiteSpace(sudoUser) && !string.Equals(sudoUser, "root", StringComparison.Ordinal))
        {
            var candidate = $"/Users/{sudoUser.Trim()}";
            if (Directory.Exists(candidate))
                return candidate;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!isElevated)
            return string.IsNullOrWhiteSpace(userProfile) ? null : userProfile;

        if (!string.IsNullOrWhiteSpace(userProfile) &&
            !userProfile.Equals("/var/root", StringComparison.Ordinal) &&
            !userProfile.Equals("/root", StringComparison.Ordinal))
        {
            return userProfile;
        }

        return null;
    }

    public static uint? ResolveUserUid(bool isElevated, Func<string, string?>? getEnv = null, Func<uint>? getUid = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        getUid ??= GetRealUid;

        if (uint.TryParse(getEnv("SATURN_USER_UID"), out var envUid) && envUid != 0)
            return envUid;

        if (uint.TryParse(getEnv("SUDO_UID"), out var sudoUid) && sudoUid != 0)
            return sudoUid;

        if (!isElevated)
        {
            var uid = getUid();
            if (uid != 0) return uid;
        }

        return null;
    }

    public static string? ResolveUserKeychainPath(
        string? userHome,
        IMacCommandExecutor exec,
        bool isElevated,
        Func<string, string?>? getEnv = null,
        Func<string, bool>? fileExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        var explicitKeychain = getEnv("SATURN_KEYCHAIN");
        if (!string.IsNullOrWhiteSpace(explicitKeychain))
            return explicitKeychain.Trim();

        if (!isElevated && OperatingSystem.IsMacOS())
        {
            var (code, output) = exec.Run("/usr/bin/security", ["default-keychain", "-d", "user"]);
            if (code == 0 && !string.IsNullOrWhiteSpace(output))
            {
                var parsed = output.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(parsed))
                    return parsed;
            }
        }

        if (!string.IsNullOrWhiteSpace(userHome))
        {
            var dbPath = Path.Combine(userHome, "Library", "Keychains", "login.keychain-db");
            if (fileExists(dbPath))
                return dbPath;

            var legacyPath = Path.Combine(userHome, "Library", "Keychains", "login.keychain");
            if (fileExists(legacyPath))
                return legacyPath;

            return dbPath;
        }

        return null;
    }

    public static void TryRestoreOwnership(string path, uint uid)
    {
        if (!OperatingSystem.IsMacOS() || uid == 0) return;
        try { _ = chown(path, uid, uint.MaxValue); } catch { /* ignore */ }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern uint getuid();

    [DllImport("libc")]
    private static extern int chown(string path, uint owner, uint group);
}
