using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Saturn.Core.Platform;
using Saturn.Core.Utils;

namespace Saturn.Platform.Mac;

/// <summary>Keychain persistence abstraction so unit tests can run without macOS Keychain access.</summary>
public interface IMacKeychainStore
{
    void SetPassword(string service, string account, string secret);
    string? GetPassword(string service, string account);
}

/// <summary>
/// macOS Keychain Services protector using AES-256-GCM envelope keys stored in Keychain
/// (with read compatibility for legacy <c>plain1:</c> entries).
/// </summary>
public sealed class MacSecretProtector : ISecretProtector, IDisposable
{
    public const string Prefix = "mac1:";
    public const string KeychainService = "org.saturn.ui.vault";
    public const string KeychainAccount = "master-key";
    private const int MaxPreservedUndecryptable = 1024;

    private readonly IMacKeychainStore _keychain;
    private readonly ConcurrentDictionary<string, byte> _preservedUndecryptable = new(StringComparer.Ordinal);
    private readonly object _keyLock = new();
    private byte[]? _cachedKey;
    private int _undecryptableCount;
    private int _decryptedCount;

    public MacSecretProtector(IMacKeychainStore? keychain = null)
    {
        _keychain = keychain ?? new SecurityCliKeychainStore();
    }

    public int UndecryptableCount => Volatile.Read(ref _undecryptableCount);
    public int DecryptedCount => Volatile.Read(ref _decryptedCount);
    public bool HasUnprotectFailures => UndecryptableCount > 0;

    public string Protect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (_preservedUndecryptable.ContainsKey(value)) return value;

        var key = GetOrCreateMasterKey();
        var plaintext = Encoding.UTF8.GetBytes(value);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var ciphertext = new byte[plaintext.Length];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);

            var payload = new byte[nonce.Length + tag.Length + ciphertext.Length];
            nonce.CopyTo(payload, 0);
            tag.CopyTo(payload, 12);
            ciphertext.CopyTo(payload, 28);
            return Prefix + Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            byte[]? plaintext = null;
            try
            {
                var payload = Convert.FromBase64String(value[Prefix.Length..]);
                if (payload.Length < 28)
                {
                    Interlocked.Increment(ref _undecryptableCount);
                    RememberUndecryptable(value);
                    AppLog.Warn("secrets", "Preserving malformed mac1: secret record.");
                    return value;
                }
                var key = TryGetMasterKey();
                if (key == null)
                {
                    Interlocked.Increment(ref _undecryptableCount);
                    RememberUndecryptable(value);
                    AppLog.Warn("secrets", "macOS Keychain master key unavailable; preserving encrypted mac1: record.");
                    return value;
                }
                var nonce = payload.AsSpan(0, 12);
                var tag = payload.AsSpan(12, 16);
                var ciphertext = payload.AsSpan(28);
                plaintext = new byte[ciphertext.Length];
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, ciphertext, tag, plaintext);
                Interlocked.Increment(ref _decryptedCount);
                return Encoding.UTF8.GetString(plaintext);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _undecryptableCount);
                RememberUndecryptable(value);
                AppLog.Warn("secrets", "macOS Keychain decryption failed; preserving encrypted record: " + ex.Message);
                return value;
            }
            finally
            {
                if (plaintext != null) CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        if (value.StartsWith(Base64SecretProtector.Prefix, StringComparison.Ordinal))
        {
            byte[]? plainBytes = null;
            try
            {
                plainBytes = Convert.FromBase64String(value[Base64SecretProtector.Prefix.Length..]);
                Interlocked.Increment(ref _decryptedCount);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (FormatException ex)
            {
                Interlocked.Increment(ref _undecryptableCount);
                RememberUndecryptable(value);
                AppLog.Warn("secrets", "Preserving undecryptable legacy secret record: " + ex.Message);
                return value;
            }
            finally
            {
                if (plainBytes != null) CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        return value;
    }

    private void RememberUndecryptable(string record)
    {
        if (_preservedUndecryptable.Count >= MaxPreservedUndecryptable)
            _preservedUndecryptable.Clear();
        _preservedUndecryptable[record] = 0;
    }

    private byte[]? TryGetMasterKey()
    {
        lock (_keyLock)
        {
            if (_cachedKey != null) return _cachedKey;
            var existing = _keychain.GetPassword(KeychainService, KeychainAccount);
            if (string.IsNullOrWhiteSpace(existing)) return null;
            var decoded = Convert.FromBase64String(existing);
            if (decoded.Length != 32)
            {
                CryptographicOperations.ZeroMemory(decoded);
                throw new CryptographicException("Invalid Keychain master key length.");
            }
            _cachedKey = decoded;
            return _cachedKey;
        }
    }

    private byte[] GetOrCreateMasterKey()
    {
        lock (_keyLock)
        {
            if (_cachedKey != null) return _cachedKey;
            var existing = _keychain.GetPassword(KeychainService, KeychainAccount);
            if (existing != null)
            {
                if (string.IsNullOrWhiteSpace(existing))
                    throw new CryptographicException("Existing Keychain master key is empty.");
                var decoded = Convert.FromBase64String(existing);
                if (decoded.Length != 32)
                {
                    CryptographicOperations.ZeroMemory(decoded);
                    throw new CryptographicException("Existing Keychain master key has invalid length.");
                }
                _cachedKey = decoded;
                return _cachedKey;
            }
            var created = RandomNumberGenerator.GetBytes(32);
            try
            {
                _keychain.SetPassword(KeychainService, KeychainAccount, Convert.ToBase64String(created));
            }
            catch
            {
                CryptographicOperations.ZeroMemory(created);
                throw;
            }
            _cachedKey = created;
            return _cachedKey;
        }
    }

    public void Dispose()
    {
        lock (_keyLock)
        {
            if (_cachedKey != null)
            {
                CryptographicOperations.ZeroMemory(_cachedKey);
                _cachedKey = null;
            }
        }
    }
}

/// <summary>Calls macOS <c>/usr/bin/security</c> to read/write generic passwords in the user login Keychain.</summary>
public sealed class SecurityCliKeychainStore : IMacKeychainStore
{
    private const int ErrSecItemNotFound = 44;

    private readonly IMacCommandExecutor _exec;
    private readonly bool _forceSupported;
    private readonly bool? _forceElevated;
    private readonly Func<string?>? _resolveUserKeychain;
    private readonly Func<uint?>? _resolveUserUid;

    public SecurityCliKeychainStore() : this(null) { }

    internal SecurityCliKeychainStore(
        IMacCommandExecutor? executor = null,
        bool? forceSupported = null,
        bool? forceElevated = null,
        Func<string?>? resolveUserKeychain = null,
        Func<uint?>? resolveUserUid = null)
    {
        _exec = executor ?? new DefaultMacCommandExecutor();
        _forceSupported = forceSupported ?? OperatingSystem.IsMacOS();
        _forceElevated = forceElevated;
        _resolveUserKeychain = resolveUserKeychain;
        _resolveUserUid = resolveUserUid;
    }

    public void SetPassword(string service, string account, string secret)
    {
        if (!_forceSupported)
            throw new PlatformNotSupportedException("macOS Keychain is only available on macOS.");

        var (elevated, uid, keychainPath) = ResolveExecutionTarget();
        static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "").Replace("\r", "");
        var keychainSuffix = string.IsNullOrWhiteSpace(keychainPath) ? "" : $" \"{Escape(keychainPath)}\"";
        var command = $"add-generic-password -U -s \"{Escape(service)}\" -a \"{Escape(account)}\" -w \"{Escape(secret)}\"{keychainSuffix}\n";

        var (code, _) = elevated && uid is > 0
            ? _exec.RunWithInput("/bin/launchctl", ["asuser", uid.Value.ToString(), "/usr/bin/security", "-i"], command)
            : _exec.RunWithInput("/usr/bin/security", ["-i"], command);
        if (code != 0)
            throw new InvalidOperationException($"/usr/bin/security failed to store Keychain item (exit code {code}).");
    }

    public string? GetPassword(string service, string account)
    {
        if (!_forceSupported) return null;

        var (elevated, uid, keychainPath) = ResolveExecutionTarget();
        var securityArgs = new List<string>
        {
            "find-generic-password",
            "-s", service,
            "-a", account,
            "-w",
        };
        if (!string.IsNullOrWhiteSpace(keychainPath))
            securityArgs.Add(keychainPath);

        int code;
        string output;
        if (elevated && uid is > 0)
        {
            var launchArgs = new List<string> { "asuser", uid.Value.ToString(), "/usr/bin/security" };
            launchArgs.AddRange(securityArgs);
            (code, output) = _exec.Run("/bin/launchctl", launchArgs);
        }
        else
        {
            (code, output) = _exec.Run("/usr/bin/security", securityArgs);
        }

        if (code == 0) return output.Trim();
        if (code == ErrSecItemNotFound) return null;
        throw new InvalidOperationException($"/usr/bin/security failed to read Keychain item (exit code {code}).");
    }

    private (bool Elevated, uint? Uid, string? KeychainPath) ResolveExecutionTarget()
    {
        var elevated = _forceElevated ?? MacUserContext.IsElevated;
        var userHome = MacUserContext.ResolveUserHome(elevated);
        var uid = _resolveUserUid != null
            ? _resolveUserUid()
            : MacUserContext.ResolveUserUid(elevated);
        var keychainPath = _resolveUserKeychain != null
            ? _resolveUserKeychain()
            : MacUserContext.ResolveUserKeychainPath(userHome, _exec, elevated);

        if (elevated && uid is null or 0 && string.IsNullOrWhiteSpace(keychainPath))
        {
            throw new InvalidOperationException(
                "Refusing to access root System keychain without a user session or login Keychain path.");
        }

        return (elevated, uid, keychainPath);
    }
}

internal static class MacSecretBackup
{
    public const string BackupSuffix = ".undecryptable.bak";

    public static (string? BackupPath, bool PreExisting) CapturePreLoadBackup(string sourcePath)
    {
        try
        {
            var backupPath = sourcePath + BackupSuffix;
            var preExisting = File.Exists(backupPath);
            if (preExisting)
                return (backupPath, true);
            if (!File.Exists(sourcePath))
                return (null, false);
            File.Copy(sourcePath, backupPath, overwrite: false);
            return (backupPath, false);
        }
        catch
        {
            return (null, false);
        }
    }

    public static void FinalizePreLoadBackup(
        string? backupPath,
        bool preExisting,
        bool hasUnprotectFailures,
        int decryptedCount)
    {
        if (string.IsNullOrWhiteSpace(backupPath)) return;
        try
        {
            if (hasUnprotectFailures) return;
            if (preExisting && decryptedCount <= 0) return;
            if (File.Exists(backupPath)) File.Delete(backupPath);
        }
        catch
        {
            // ignore
        }
    }
}
