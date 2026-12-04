using System.Text.Json;
using AiAssistant.Application.Ports;

namespace AiAssistant.Storage;

/// <summary>
/// Persists the 「隐私与控制」 evidence-channel switches as a small JSON document in the user data
/// directory. Environment variables are not read here: an explicitly set variable is evaluated by the
/// composition root (see <c>PrivacyChannelPolicy</c>) and outranks whatever this file contains.
/// </summary>
public sealed class PrivacyChannelSettingsStore : IPrivacyChannelSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly Lock _sync = new();
    private PrivacyChannelSettings _settings;

    public PrivacyChannelSettingsStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "privacy-channels.json");
        _settings = LoadFromDisk();
    }

    public PrivacyChannelSettings Load()
    {
        lock (_sync)
        {
            return _settings;
        }
    }

    public async Task SaveAsync(PrivacyChannelSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var document = new PrivacyChannelDocument(
            settings.MeetingTranscriptionEnabled,
            settings.BrowserTabIngestEnabled);
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions, ct);
            }

            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        lock (_sync)
        {
            _settings = settings;
        }
    }

    private PrivacyChannelSettings LoadFromDisk()
    {
        if (!File.Exists(_filePath))
        {
            return PrivacyChannelSettings.Default;
        }

        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var document = JsonSerializer.Deserialize<PrivacyChannelDocument>(stream, JsonOptions);
            return document is null
                ? PrivacyChannelSettings.Default
                : new PrivacyChannelSettings(document.MeetingTranscriptionEnabled, document.BrowserTabIngestEnabled);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A corrupt or unreadable file must not block startup; the documented defaults win.
            return PrivacyChannelSettings.Default;
        }
    }

    private sealed record PrivacyChannelDocument(bool MeetingTranscriptionEnabled, bool BrowserTabIngestEnabled);
}
