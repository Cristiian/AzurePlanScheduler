namespace Scaler.Core.Settings;

/// <summary>The single copy of the settings that every part of the app reads and changes.</summary>
public interface ISettingsService
{
    AppSettings Current { get; }

    /// <summary>Set when the stored file could not be used.</summary>
    string? LoadWarning { get; }

    /// <summary>
    /// Applies a change and saves it. The change stays in memory even when saving throws.
    /// </summary>
    void Update(Action<AppSettings> change);
}

public sealed class SettingsService : ISettingsService
{
    private readonly ISettingsStore _store;
    private readonly Lock _gate = new();

    public SettingsService(ISettingsStore store)
    {
        _store = store;
        var loaded = store.Load();
        Current = loaded.Settings;
        LoadWarning = loaded.Warning;
    }

    public AppSettings Current { get; }

    public string? LoadWarning { get; }

    public void Update(Action<AppSettings> change)
    {
        lock (_gate)
        {
            change(Current);
            _store.Save(Current);
        }
    }
}
