using AiAssistant.Application.Ports;

namespace AiAssistant.Models;

/// <summary>
/// Whole-file AES-GCM encrypted secret store for endpoint API keys and client certificate passwords.
/// The wrapping key comes from the OS key store; models.json only contains secret references.
/// </summary>
public sealed class ProtectedModelSecretStore : IDisposable
{
    private readonly ProtectedFileSecretStore _store;

    public ProtectedModelSecretStore(string directory, IKeyStore keyStore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(keyStore);
        Directory.CreateDirectory(directory);
        _store = new ProtectedFileSecretStore(
            Path.Combine(directory, "model-secrets.enc"),
            keyName: "model-endpoint-secrets-v1",
            aad: "AiAssistant.Models.EndpointSecrets.v1",
            keyStore);
    }

    public Task<string?> GetAsync(string name, CancellationToken ct) => _store.GetAsync(name, ct);

    public Task SetAsync(string name, string value, CancellationToken ct) => _store.SetAsync(name, value, ct);

    public Task<bool> DeleteAsync(string name, CancellationToken ct) => _store.DeleteAsync(name, ct);

    /// <summary>Lists secret names only; values are never returned.</summary>
    public Task<IReadOnlyList<string>> ListNamesAsync(CancellationToken ct) => _store.ListNamesAsync(ct);

    public void Dispose() => _store.Dispose();
}

public sealed class ModelSecretResolver(ProtectedModelSecretStore store) : IModelSecretResolver
{
    public async Task<string?> ResolveAsync(string reference, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        if (reference.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            return Environment.GetEnvironmentVariable(reference[4..]);
        }

        return await store.GetAsync(reference, ct);
    }
}

/// <summary>Application-facing administration of endpoint secrets; never exposes stored values.</summary>
public sealed class ModelSecretAdmin(ProtectedModelSecretStore store) : AiAssistant.Application.Ports.IModelSecretAdmin
{
    public Task<IReadOnlyList<string>> ListNamesAsync(CancellationToken ct) => store.ListNamesAsync(ct);

    public Task SetAsync(string name, string value, CancellationToken ct) => store.SetAsync(name, value, ct);

    public Task<bool> DeleteAsync(string name, CancellationToken ct) => store.DeleteAsync(name, ct);
}
