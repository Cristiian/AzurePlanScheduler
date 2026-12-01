using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Scaler.Core.Cloud;
using Scaler.Wpf.Services;

namespace Scaler.Wpf.ViewModels;

/// <param name="Id">Null means every subscription.</param>
public sealed record SubscriptionOption(string? Id, string Label)
{
    public override string ToString() => Label;
}

public sealed record AppRow(AppServiceInfo App, string Subscription);

public sealed record DatabaseRow(SqlDatabaseInfo Database, string Subscription);

public sealed record ServerRow(DatabaseServerInfo Server, string Subscription)
{
    public string Engine => Server.Engine == ServerEngine.PostgreSql ? "PostgreSQL" : "MySQL";
}

/// <summary>Everything found in the signed-in subscriptions, filtered by one of them.</summary>
public sealed partial class ResourcesViewModel : PageViewModel
{
    private static readonly SubscriptionOption All = new(null, "All subscriptions");

    private readonly InventoryStore _store;
    private readonly IDetailPages _details;
    private readonly INavigator _navigator;
    private bool _rebuilding;

    [ObservableProperty]
    private IReadOnlyList<SubscriptionOption> _options = [All];

    [ObservableProperty]
    private SubscriptionOption _selectedOption = All;

    [ObservableProperty]
    private IReadOnlyList<AppRow> _apps = [];

    [ObservableProperty]
    private IReadOnlyList<DatabaseRow> _databases = [];

    [ObservableProperty]
    private IReadOnlyList<ServerRow> _servers = [];

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>Shown in place of a table with no rows.</summary>
    [ObservableProperty]
    private string _emptyText = "Not read yet.";

    [ObservableProperty]
    private string _status = "Not read yet";

    /// <summary>What stops the list from being complete, one line each.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _problems = [];

    public ResourcesViewModel(InventoryStore store, IDetailPages details, INavigator navigator)
        : base("Resources")
    {
        _store = store;
        _details = details;
        _navigator = navigator;
        _store.Changed += (_, _) => Rebuild();
    }

    [RelayCommand]
    private Task RefreshAsync() => _store.RefreshAsync();

    [RelayCommand]
    private void OpenApp(AppRow row) => _navigator.Open(_details.ForApp(row.App));

    [RelayCommand]
    private void OpenDatabase(DatabaseRow row) => _navigator.Open(_details.ForDatabase(row.Database));

    [RelayCommand]
    private void OpenServer(ServerRow row) => _navigator.Open(_details.ForServer(row.Server));

    partial void OnSelectedOptionChanged(SubscriptionOption value)
    {
        if (!_rebuilding)
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        _rebuilding = true;
        try
        {
            var selectedId = SelectedOption?.Id;
            var options = new List<SubscriptionOption> { All };
            options.AddRange(_store.Subscriptions.Select(s => new SubscriptionOption(s.Id, LabelFor(s))));
            if (!options.SequenceEqual(Options))
            {
                Options = options;
            }

            // A subscription that disappeared falls back to all of them.
            SelectedOption = Options.FirstOrDefault(o => o.Id == selectedId) ?? All;
        }
        finally
        {
            _rebuilding = false;
        }

        var shown = _store.Inventories
            .Where(i => SelectedOption.Id is null || i.Subscription.Id == SelectedOption.Id)
            .ToList();

        Apps = [.. shown.SelectMany(i => i.Apps.Select(a => new AppRow(a, AccountFor(i.Subscription))))
            .OrderBy(r => r.App.Name, StringComparer.OrdinalIgnoreCase)];
        Databases = [.. shown.SelectMany(i => i.Databases.Select(d => new DatabaseRow(d, AccountFor(i.Subscription))))
            .OrderBy(r => r.Database.Name, StringComparer.OrdinalIgnoreCase)];
        Servers = [.. shown.SelectMany(i => i.Servers.Select(s => new ServerRow(s, AccountFor(i.Subscription))))
            .OrderBy(r => r.Server.Name, StringComparer.OrdinalIgnoreCase)];

        var problems = new List<string>();
        if (_store.Problem is not null)
        {
            problems.Add(_store.Problem);
        }

        problems.AddRange(_store.Notices);
        problems.AddRange(shown.SelectMany(i => i.Problems.Select(p =>
            i.SignInNeeded
                ? $"{LabelFor(i.Subscription)}: sign-in needed. See Accounts."
                : $"{LabelFor(i.Subscription)}: {p}")));
        if (!_store.IsLoading && _store.LastRefresh is not null && _store.Subscriptions.Count == 0)
        {
            problems.Add("No signed-in subscription was found. See Accounts.");
        }

        Problems = problems;
        IsLoading = _store.IsLoading;
        EmptyText = _store.IsLoading ? "Reading…" : "None found in this selection.";
        Status = StatusText();
    }

    private string StatusText()
    {
        if (_store.IsLoading)
        {
            return _store.Subscriptions.Count == 0
                ? "Looking for your subscriptions…"
                : $"Reading Azure: {_store.Inventories.Count} of {_store.Subscriptions.Count} subscriptions";
        }

        return _store.LastRefresh is { } time
            ? $"Read at {time.ToString("HH:mm", CultureInfo.InvariantCulture)}"
            : "Not read yet";
    }

    // The tables show the signed-in user. The subscription name is added only when that
    // user has several subscriptions.
    private string AccountFor(SubscriptionInfo subscription) =>
        _store.Subscriptions.Count(s => s.User == subscription.User) > 1
            ? LabelFor(subscription)
            : subscription.User;

    // Two accounts often give their subscriptions the same name, so the user is shown too.
    private static string LabelFor(SubscriptionInfo subscription) =>
        $"{subscription.Name} ({subscription.User})";
}
