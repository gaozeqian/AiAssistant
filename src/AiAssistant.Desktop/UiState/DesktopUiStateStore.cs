using System.Text.Json;
using AiAssistant.Application.Diagnostics;

namespace AiAssistant.Desktop.UiState;

/// <summary>
/// Atomic reader/writer for <c>ui-state.json</c> in the data directory. A corrupt or unreadable file
/// never blocks startup; the window falls back to its built-in geometry and centered placement.
/// </summary>
public sealed class DesktopUiStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _filePath;
    private readonly Lock _sync = new();

    public DesktopUiStateStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "ui-state.json");
    }

    public DesktopUiState Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_filePath))
            {
                return new DesktopUiState();
            }

            try
            {
                using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var document = JsonDocument.Parse(stream);
                if (!document.RootElement.TryGetProperty("version", out var versionElement) ||
                    !versionElement.TryGetInt32(out var version) ||
                    version != DesktopUiState.CurrentVersion)
                {
                    // 0.1.x files used positional page indexes; reset the whole desktop state.
                    return new DesktopUiState();
                }

                return document.RootElement.Deserialize<DesktopUiState>(JsonOptions) ?? new DesktopUiState();
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return new DesktopUiState();
            }
        }
    }

    /// <summary>Synchronous on purpose: window close must finish before the process exits.</summary>
    public void Save(DesktopUiState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, state, JsonOptions);
                }

                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Window memory is a convenience; a read-only data directory must not break quit.
                SuppressedExceptionLog.Trace("Desktop.DesktopUiStateStore.Save", ex);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    SuppressedExceptionLog.Trace("Desktop.DesktopUiStateStore.SaveCleanup", ex);
                }
            }
        }
    }
}
