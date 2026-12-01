using Microsoft.Extensions.Logging;

namespace Scaler.Core.Cloud;

/// <summary>
/// The Automation accounts found by <see cref="InventoryStore"/>, read in detail after
/// each inventory read. Call it from the UI thread.
/// </summary>
public sealed class AutomationStore
{
    private readonly InventoryStore _inventory;
    private readonly IAutomationReader _reader;
    private readonly ILogger<AutomationStore> _log;
    private DateTimeOffset? _seen;
    private Task _running = Task.CompletedTask;
    private bool _again;

    public AutomationStore(InventoryStore inventory, IAutomationReader reader, ILogger<AutomationStore> log)
    {
        _inventory = inventory;
        _reader = reader;
        _log = log;
        _inventory.Changed += OnInventoryChanged;
    }

    public event EventHandler? Changed;

    public bool IsLoading { get; private set; }

    public DateTimeOffset? LastRefresh { get; private set; }

    public IReadOnlyList<AutomationDetails> Accounts { get; private set; } = [];

    /// <summary>
    /// Reads every account again. A call made while reading is answered by the same task,
    /// which then reads once more.
    /// </summary>
    public Task RefreshAsync()
    {
        if (!_running.IsCompleted)
        {
            _again = true;
            return _running;
        }

        return _running = LoadAsync();
    }

    /// <summary>Completes when any read in progress has finished.</summary>
    public Task WhenIdleAsync() => _running;

    private void OnInventoryChanged(object? sender, EventArgs e)
    {
        if (!_inventory.IsLoading && _inventory.LastRefresh != _seen)
        {
            _seen = _inventory.LastRefresh;
            _ = RefreshAsync();
        }
    }

    private async Task LoadAsync()
    {
        IsLoading = true;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            do
            {
                _again = false;
                var targets = _inventory.Inventories
                    .SelectMany(i => i.AutomationAccounts.Select(a => new AutomationRef(i.Subscription, a)))
                    .ToList();
                Accounts = await Task.WhenAll(targets.Select(ReadOneAsync));
                LastRefresh = DateTimeOffset.Now;
            }
            while (_again);
        }
        finally
        {
            IsLoading = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<AutomationDetails> ReadOneAsync(AutomationRef target)
    {
        try
        {
            return await Task.Run(() => _reader.ReadAsync(target));
        }
        catch (Exception error)
        {
            _log.LogError(error, "Reading Automation account {Account} failed", target.Account.Name);
            return new AutomationDetails(
                target, null, [], [], [], [], [],
                [$"{target.Account.Name} could not be read. The log has the details."])
            {
                JobsRead = false,
            };
        }
    }
}
