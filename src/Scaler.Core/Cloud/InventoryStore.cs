using Microsoft.Extensions.Logging;

namespace Scaler.Core.Cloud;

/// <summary>
/// What the screens show: the signed-in subscriptions and what was read from each.
/// Call it from the UI thread; <see cref="Changed"/> is raised on the caller's context.
/// </summary>
public sealed class InventoryStore(
    ISubscriptionSource source,
    IResourceReader reader,
    ILogger<InventoryStore> log)
{
    private readonly Dictionary<string, SubscriptionInventory> _inventories = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler? Changed;

    public bool IsLoading { get; private set; }

    public bool CliFound { get; private set; } = true;

    public string? Problem { get; private set; }

    public DateTimeOffset? LastRefresh { get; private set; }

    public IReadOnlyList<SubscriptionInfo> Subscriptions { get; private set; } = [];

    /// <summary>The subscriptions read so far, in the order of <see cref="Subscriptions"/>.</summary>
    public IReadOnlyList<SubscriptionInventory> Inventories =>
        [.. Subscriptions.Select(s => _inventories.GetValueOrDefault(s.Id)).OfType<SubscriptionInventory>()];

    /// <summary>Reads everything again. A call made while one is running does nothing.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        Problem = null;
        OnChanged();
        try
        {
            var accounts = await Task.Run(() => source.GetAsync(cancellationToken), cancellationToken);
            CliFound = accounts.CliFound;
            Problem = accounts.Problem;

            // A failed listing keeps what was shown before.
            if (accounts.Problem is null)
            {
                Subscriptions = accounts.Subscriptions;
                _inventories.Clear();
                OnChanged();

                var pending = Subscriptions.Select(s => ReadOneAsync(s, cancellationToken)).ToList();
                while (pending.Count > 0)
                {
                    var finished = await Task.WhenAny(pending);
                    pending.Remove(finished);
                    var inventory = await finished;
                    _inventories[inventory.Subscription.Id] = inventory;
                    OnChanged();
                }

                LastRefresh = DateTimeOffset.Now;
            }
        }
        finally
        {
            IsLoading = false;
            OnChanged();
        }
    }

    private async Task<SubscriptionInventory> ReadOneAsync(SubscriptionInfo subscription, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => reader.ReadAsync(subscription, cancellationToken), cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // One subscription must not stop the others.
            log.LogError(error, "Reading subscription {Subscription} failed", subscription.Id);
            return SubscriptionInventory.Failed(subscription, "It could not be read. The log has the details.");
        }
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
