namespace Scaler.Core;

/// <summary>Where the app keeps its local files.</summary>
public sealed record AppPaths(string DataFolder)
{
    public string SettingsFile => Path.Combine(DataFolder, "settings.json");

    public string LogFolder => Path.Combine(DataFolder, "logs");

    public static AppPaths ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AzurePlanScheduler"));
}
