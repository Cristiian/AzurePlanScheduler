using System.Text.Json;
using System.Text.Json.Serialization;

namespace Scaler.Core.Settings;

/// <param name="Warning">Set when the stored file could not be used.</param>
public sealed record SettingsLoadResult(AppSettings Settings, string? Warning = null);

public interface ISettingsStore
{
    SettingsLoadResult Load();

    void Save(AppSettings settings);
}

/// <summary>Keeps the settings in a JSON file.</summary>
public sealed class SettingsStore(string filePath) : ISettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// A missing file gives the defaults. A damaged file is set aside, never overwritten.
    /// A file that cannot be read throws, so a later save cannot replace it with defaults.
    /// </summary>
    public SettingsLoadResult Load()
    {
        if (!File.Exists(filePath))
        {
            return new SettingsLoadResult(new AppSettings());
        }

        var text = File.ReadAllText(filePath);
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(text, Json)
                           ?? throw new JsonException("The settings file is empty.");

            // An explicit null in the file would otherwise replace the empty lists.
            settings.SignIn ??= new SignInSettings();
            settings.Accounts ??= [];
            settings.Limits ??= [];
            settings.Usage ??= [];
            return new SettingsLoadResult(settings);
        }
        catch (JsonException error)
        {
            var kept = $"{filePath}.invalid-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
            File.Move(filePath, kept);
            return new SettingsLoadResult(
                new AppSettings(),
                $"The settings file was damaged ({error.Message}). It was kept as {kept}.");
        }
    }

    /// <summary>Writes a temporary file first, so an interrupted save keeps the old one.</summary>
    public void Save(AppSettings settings)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
        Directory.CreateDirectory(folder);

        var temporary = filePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Json));
        File.Move(temporary, filePath, overwrite: true);
    }
}
