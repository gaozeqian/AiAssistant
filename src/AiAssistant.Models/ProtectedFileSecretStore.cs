using System.Security.Cryptography;
using System.Text.Json;
using AiAssistant.Application.Ports;

namespace AiAssistant.Models;

/// <summary>
/// Whole-file AES-GCM encrypted name/value store. The wrapping key comes from the OS key store and
/// the AAD namespaces each store's file format, so model endpoint secrets and calendar credentials
/// cannot be decrypted as each other.
/// </summary>
public sealed class ProtectedFileSecretStore : IDisposable
{
    private static readonly byte[] Magic = "AIM2"u8.ToArray();
    private readonly string _filePath;
    private readonly string _keyName;
    private readonly byte[] _aad;
    private readonly IKeyStore _keyStore;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProtectedFileSecretStore(string filePath, string keyName, string aad, IKeyStore keyStore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyName);
        ArgumentException.ThrowIfNullOrWhiteSpace(aad);
        ArgumentNullException.ThrowIfNull(keyStore);
        _filePath = filePath;
        _keyName = keyName;
        _aad = System.Text.Encoding.UTF8.GetBytes(aad);
        _keyStore = keyStore;
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    public async Task<string?> GetAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var all = await LoadAllAsync(ct);
        return all.TryGetValue(name, out var value) ? value : null;
    }

    public async Task SetAsync(string name, string value, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        await _gate.WaitAsync(ct);
        try
        {
            var all = await LoadAllUnlockedAsync(ct);
            all[name] = value;
            await SaveAllUnlockedAsync(all, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _gate.WaitAsync(ct);
        try
        {
            var all = await LoadAllUnlockedAsync(ct);
            if (!all.Remove(name))
            {
                return false;
            }

            await SaveAllUnlockedAsync(all, ct);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ListNamesAsync(CancellationToken ct)
    {
        var all = await LoadAllAsync(ct);
        return all.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    private async Task<Dictionary<string, string>> LoadAllAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await LoadAllUnlockedAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> LoadAllUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var payload = await File.ReadAllBytesAsync(_filePath, ct);
        if (payload.Length < 33 || !payload.AsSpan(0, 4).SequenceEqual(Magic))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var key = await _keyStore.GetOrCreateMasterKeyAsync(_keyName, ct);
        byte[]? plaintext = null;
        try
        {
            plaintext = new byte[payload.Length - 32];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(payload.AsSpan(4, 12), payload.AsSpan(32), payload.AsSpan(16, 16), plaintext, _aad);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(plaintext)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (CryptographicException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            CryptographicOperations.ZeroMemory(key);
        }
    }

    private async Task SaveAllUnlockedAsync(Dictionary<string, string> values, CancellationToken ct)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(values);
        var key = await _keyStore.GetOrCreateMasterKeyAsync(_keyName, ct);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag, _aad);
            }

            var output = new byte[32 + ciphertext.Length];
            Magic.CopyTo(output, 0);
            nonce.CopyTo(output, 4);
            tag.CopyTo(output, 16);
            ciphertext.CopyTo(output, 32);
            var temp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, output, ct);
                File.Move(temp, _filePath, overwrite: true);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(_filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }

            CryptographicOperations.ZeroMemory(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public void Dispose() => _gate.Dispose();
}
