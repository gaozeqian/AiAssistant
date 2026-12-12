using AiAssistant.Application.Ports;
using Avalonia.Styling;

namespace AiAssistant.Desktop.Services;

/// <summary>Explicit user choice for the shell theme; <see cref="System"/> follows the OS live.</summary>
public enum ThemeChoice
{
    System,
    Light,
    Dark,
}

/// <summary>
/// Single place where the theme precedence is decided: UI choice first, environment seed only when
/// no choice exists, OS otherwise. High contrast always wins and keeps the OS light/dark direction.
/// </summary>
public sealed class ThemeService
{
    private readonly IUserPreferencesAdmin? _preferences;

    public ThemeService(IUserPreferencesAdmin? preferences = null)
    {
        _preferences = preferences;
    }

    /// <summary>Normalizes a persisted/environment value; unknown strings behave as "not chosen".</summary>
    public static string? Normalize(string? value) =>
        value is "light" or "dark" or "system" ? value : null;

    /// <summary>Resolves the variant to render from the preference, environment seed and OS state.</summary>
    public static ThemeVariant Resolve(
        string? preference,
        string? environment,
        ThemeVariant operatingSystemVariant,
        bool highContrast)
    {
        if (highContrast)
        {
            // Avalonia no longer exposes the user's high-contrast palette; keeping the OS light/dark
            // direction is the only safe way to pair our maximum-contrast palette with Fluent controls.
            return operatingSystemVariant;
        }

        var choice = Normalize(preference) ?? Normalize(environment);
        return choice switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => operatingSystemVariant,
        };
    }

    public static string ToPreference(ThemeChoice choice) => choice switch
    {
        ThemeChoice.Light => "light",
        ThemeChoice.Dark => "dark",
        _ => "system",
    };

    public async Task SetAsync(ThemeChoice choice, CancellationToken ct = default)
    {
        if (_preferences is null)
        {
            return;
        }

        await _preferences.SetThemeAsync(ToPreference(choice), ct);
    }
}
