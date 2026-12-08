using System.Text.Json;
using System.Text.Json.Serialization;
using AiAssistant.Application.Ports;

namespace AiAssistant.Storage;

/// <summary>
/// Persists the desktop preference choices as <c>preferences.json</c> in the user data directory.
/// Environment variables are not read here: the composition root resolves the documented precedence
/// (UI choice &gt; environment seed &gt; default) and only writes explicit UI choices to this file.
/// </summary>
public sealed class UserPreferencesStore : IUserPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _filePath;
    private readonly Lock _sync = new();
    private UserPreferencesData _data;

    public UserPreferencesStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "preferences.json");
        _data = LoadFromDisk();
    }

    public UserPreferencesData Load()
    {
        lock (_sync)
        {
            return _data;
        }
    }

    public async Task SaveAsync(UserPreferencesData data, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, data, JsonOptions, ct);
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
            _data = data;
        }
    }

    private UserPreferencesData LoadFromDisk()
    {
        if (!File.Exists(_filePath))
        {
            return new UserPreferencesData();
        }

        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return JsonSerializer.Deserialize<UserPreferencesData>(stream, JsonOptions) ?? new UserPreferencesData();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A corrupt file must not block startup; the environment and defaults take over.
            return new UserPreferencesData();
        }
    }
}
