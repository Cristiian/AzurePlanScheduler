using Scaler.Core.Cloud;
using Scaler.Core.Setup;

namespace Scaler.Wpf.ViewModels;

/// <summary>
/// The buttons of an app's screen that change it: restart, stop or start, and, for a plan the
/// app schedules, scale up or down now to the two tiers of its entry.
/// </summary>
public static class AppActions
{
    public static IReadOnlyList<PageAction> For(
        AppServiceInfo app,
        string siteId,
        SubscriptionInfo subscription,
        ManagedPlan? managed,
        IAppOperator operations,
        Func<Task> readAgain,
        int? instances = null,
        bool? alwaysOn = null)
    {
        var actions = new List<PageAction>();
        var where = $"{app.Name} ({subscription.Name})";

        Func<Task<string?>> Then(Func<Task> change) => async () =>
        {
            await Task.Run(change);
            await readAgain();
            return null;
        };

        if (app.State.Equals("Running", StringComparison.OrdinalIgnoreCase))
        {
            actions.Add(new PageAction(
                "Restart", "Restart the app?",
                $"This restarts {where}. It does not answer for a moment.",
                $"Restarting {app.Name}…",
                Then(() => operations.RestartAsync(subscription, siteId))));
            actions.Add(new PageAction(
                "Stop", "Stop the app?",
                $"This stops {where}: it answers nobody until it is started again. The plan keeps its tier, and its cost.",
                $"Stopping {app.Name}…",
                Then(() => operations.StopAsync(subscription, siteId))));
        }
        else if (app.State.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
        {
            actions.Add(new PageAction(
                "Start", "Start the app?",
                $"This starts {where}.",
                $"Starting {app.Name}…",
                Then(() => operations.StartAsync(subscription, siteId))));
        }

        if (managed?.Entry is { } entry)
        {
            var apps = string.Join(", ", entry.Sites.Select(s => s.Name));
            var next = $"{Environment.NewLine}{Environment.NewLine}If the schedule '{entry.Schedule}' is on, its next run changes the tier again.";
            // The tier as the list of apps reads it: "B1 Basic" is the sku, then the tier.
            var sku = app.Tier.Split(' ')[0];
            bool On(TierEntry tier) => sku.Equals(tier.Sku, StringComparison.OrdinalIgnoreCase);

            // Scaling up still has work on the right tier when the instances or this app's Always On differ.
            var wantsAlwaysOn = entry.Sites.Any(s => s.AlwaysOn && s.Name.Equals(app.Name, StringComparison.OrdinalIgnoreCase));
            var otherCount = entry.Up.Instances is { } wanted && instances is { } now && wanted != now;
            var upDone = On(entry.Up) && !otherCount && !(wantsAlwaysOn && alwaysOn == false);

            actions.Add(Scale(
                "Scale up now", entry.Up, app, apps, next,
                entry.Sites.Any(s => s.AlwaysOn) ? " Always On is turned on." : "",
                () => operations.ScaleUpAsync(subscription, entry), readAgain,
                upDone ? $"The plan is already on {entry.Up.Sku}." : null));
            actions.Add(Scale(
                "Scale down now", entry.Down, app, apps, next,
                " Always On is turned off first. Nothing is changed if something blocks that tier.",
                () => operations.ScaleDownAsync(subscription, entry), readAgain,
                On(entry.Down) ? $"The plan is already on {entry.Down.Sku}." : null));
        }

        return actions;
    }

    private static PageAction Scale(
        string text,
        TierEntry tier,
        AppServiceInfo app,
        string apps,
        string next,
        string effect,
        Func<Task<ScaleResult>> change,
        Func<Task> readAgain,
        string? nothingToDo) =>
        new(
            $"{text} ({tier.Sku})",
            $"{text}?",
            $"This changes the plan {app.PlanName}, now {app.Tier}, to {tier.Sku} {tier.Tier}, with its apps: {apps}.{effect}"
            + $" What it costs changes with the tier.{next}",
            $"Changing {app.PlanName} to {tier.Sku}… this can take a minute.",
            async () =>
            {
                var result = await Task.Run(change);
                await readAgain();
                return result.Succeeded ? null : result.Message;
            },
            nothingToDo,
            nothingToDo is null);
}
