using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Scaler.Core.Cloud;
using Scaler.Core.Settings;
using Scaler.Core.Setup;
using Scaler.Wpf.ViewModels;

namespace Scaler.Tests;

public sealed class AlertTests
{
    private const string Insights = "/subscriptions/sub-1/resourceGroups/rg/providers/Microsoft.Insights";
    private const string RuleId = $"{Insights}/metricAlerts/auto-jobs";
    private const string GroupId = $"{Insights}/actionGroups/auto-alerts";

    private static readonly AutomationDetails Account = new(
        new AutomationRef(Sample.First, new AutomationAccountInfo("sub-1", "rg", "auto")),
        "identity", [], [], [new RunbookInfo("Scale-Resources", "Published", "PowerShell", null)], [], [], []);

    private static AlertInfo Alert(bool enabled = true, string status = "Failed", params string[] recipients) =>
        new("auto-jobs", enabled, [status], ["*"], recipients.Length == 0 ? ["a@example.com"] : recipients)
        {
            Id = RuleId,
            ActionGroups = [GroupId],
        };

    private static AlertSettings Settings(bool enabled = true, AlertResults results = AlertResults.Failures, params string[] to) =>
        new(enabled, results, to.Length == 0 ? ["a@example.com"] : to);

    private static FakeArm Azure() => new FakeArm()
        .Answer(RuleId, """
            {"id":"x","properties":{"criteria":{"odata.type":"Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria","allOf":[
              {"name":"Metric1","metricName":"TotalJob","threshold":1,"dimensions":[
                {"name":"Runbook","operator":"Include","values":["*"]},{"name":"Status","operator":"Include","values":["Failed"]}]}]}}}
            """)
        .Answer(GroupId, """
            {"location":"Global","tags":{"owner":"ops"},"properties":{"groupShortName":"AzScaler","enabled":true,
              "smsReceivers":[{"name":"sms","countryCode":"1","phoneNumber":"5550100"}],
              "emailReceivers":[{"name":"email1","emailAddress":"a@example.com","useCommonAlertSchema":true,"status":"Enabled"}]}}
            """);

    [Fact]
    public void The_job_results_are_read_from_the_filter()
    {
        Assert.Equal(AlertResults.Failures, AlertRules.ResultsOf(["Failed"]));
        Assert.Equal(AlertResults.All, AlertRules.ResultsOf(["*"]));
        Assert.Equal(AlertResults.All, AlertRules.ResultsOf([]));
        Assert.Equal(AlertResults.Other, AlertRules.ResultsOf(["Failed", "Suspended"]));
    }

    [Fact]
    public void Addresses_are_split_and_checked()
    {
        Assert.Equal(["a@example.com", "b@example.com"], AlertRules.Addresses("a@example.com, b@example.com;A@example.com\n"));
        Assert.Contains("at least one", AlertRules.Problem(new AlertSettings(true, AlertResults.All, [])));
        foreach (var bad in new[] { "nobody", "a@b", "a@@example.com", "a b@example.com", "a@example." })
        {
            Assert.Contains("not an email", AlertRules.Problem(new AlertSettings(true, AlertResults.All, [bad])));
        }
    }

    [Fact]
    public async Task Switching_it_off_patches_only_that()
    {
        var writer = new FakeWriter();

        await new AlertEditor(Azure(), writer).SaveAsync(Account, Alert(), Settings(enabled: false));

        var write = Assert.Single(writer.Writes);
        Assert.Equal(HttpMethod.Patch, write.Method);
        Assert.StartsWith(RuleId, write.Path);
        Assert.Equal("""{"properties":{"enabled":false}}""", write.Body);
    }

    [Fact]
    public async Task Changing_the_results_keeps_the_rest_of_the_condition()
    {
        var writer = new FakeWriter();

        await new AlertEditor(Azure(), writer).SaveAsync(Account, Alert(), Settings(results: AlertResults.All));

        using var body = JsonDocument.Parse(Assert.Single(writer.Writes).Body!);
        var condition = body.RootElement.GetProperty("properties").GetProperty("criteria").GetProperty("allOf")[0];
        Assert.Equal("TotalJob", condition.GetProperty("metricName").GetString());
        var dimensions = condition.GetProperty("dimensions").EnumerateArray().ToList();
        Assert.Equal(2, dimensions.Count);
        Assert.Equal("*", dimensions.Single(d => d.GetProperty("name").GetString() == "Status").GetProperty("values")[0].GetString());
    }

    [Fact]
    public async Task New_recipients_are_written_to_the_group_without_losing_what_else_it_holds()
    {
        var writer = new FakeWriter();

        await new AlertEditor(Azure(), writer).SaveAsync(Account, Alert(), Settings(to: ["a@example.com", "b@example.com"]));

        var write = Assert.Single(writer.Writes);
        Assert.Equal(HttpMethod.Put, write.Method);
        Assert.StartsWith(GroupId, write.Path);
        using var body = JsonDocument.Parse(write.Body!);
        var root = body.RootElement;
        Assert.Equal("ops", root.GetProperty("tags").GetProperty("owner").GetString());
        var properties = root.GetProperty("properties");
        Assert.Equal(1, properties.GetProperty("smsReceivers").GetArrayLength());
        var emails = properties.GetProperty("emailReceivers").EnumerateArray().ToList();
        Assert.Equal(["a@example.com", "b@example.com"], emails.Select(e => e.GetProperty("emailAddress").GetString()));
        // The one that stayed keeps its name and settings; the new one gets a name of its own.
        Assert.Equal("email1", emails[0].GetProperty("name").GetString());
        Assert.True(emails[0].GetProperty("useCommonAlertSchema").GetBoolean());
        Assert.NotEqual("email1", emails[1].GetProperty("name").GetString());
        Assert.False(emails[0].TryGetProperty("status", out _));
    }

    [Fact]
    public async Task An_alert_with_two_groups_cannot_have_its_recipients_changed_here()
    {
        var writer = new FakeWriter();
        var two = Alert() with { ActionGroups = [GroupId, $"{GroupId}-2"] };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AlertEditor(Azure(), writer).SaveAsync(Account, two, Settings(to: ["b@example.com"])));

        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task Creating_makes_the_group_and_then_the_rule_on_the_account()
    {
        var writer = new FakeWriter();

        await new AlertEditor(new FakeArm(), writer).CreateAsync(Account, Settings());

        Assert.Equal(3, writer.Writes.Count);
        Assert.Contains("Microsoft.Insights/register", writer.Writes[0].Path);
        Assert.StartsWith(GroupId, writer.Writes[1].Path);
        Assert.StartsWith(RuleId, writer.Writes[2].Path);
        using var rule = JsonDocument.Parse(writer.Writes[2].Body!);
        var properties = rule.RootElement.GetProperty("properties");
        Assert.Equal(Account.Reference.Id, properties.GetProperty("scopes")[0].GetString());
        Assert.Equal(GroupId, properties.GetProperty("actions")[0].GetProperty("actionGroupId").GetString());
        var status = properties.GetProperty("criteria").GetProperty("allOf")[0].GetProperty("dimensions")[1];
        Assert.Equal("Failed", status.GetProperty("values")[0].GetString());
    }

    [Fact]
    public async Task Something_that_exists_is_not_overwritten()
    {
        var writer = new FakeWriter();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new AlertEditor(Azure(), writer).CreateAsync(Account, Settings()));

        Assert.Contains("already exists", error.Message);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task A_test_email_goes_to_the_recipients_of_the_group()
    {
        var writer = new FakeWriter();

        await new AlertEditor(Azure(), writer).TestEmailAsync(Account, Alert());

        var write = Assert.Single(writer.Writes);
        Assert.Equal(HttpMethod.Post, write.Method);
        Assert.Equal($"{GroupId}/createNotifications?api-version=2023-01-01", write.Path);
        using var body = JsonDocument.Parse(write.Body!);
        Assert.Equal("metricstaticthreshold", body.RootElement.GetProperty("alertType").GetString());
        var receiver = body.RootElement.GetProperty("emailReceivers")[0];
        Assert.Equal("a@example.com", receiver.GetProperty("emailAddress").GetString());
        // As the group holds it, not as the app would name it.
        Assert.Equal("email1", receiver.GetProperty("name").GetString());
        Assert.True(receiver.GetProperty("useCommonAlertSchema").GetBoolean());
        Assert.False(receiver.TryGetProperty("status", out _));
    }

    [Fact]
    public async Task An_unverified_address_gets_no_test_and_the_reason_says_how_to_verify()
    {
        var writer = new FakeWriter();
        var alert = Alert() with { Unverified = ["a@example.com"] };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new AlertEditor(Azure(), writer).TestEmailAsync(Account, alert));

        Assert.Contains("a@example.com is not verified yet", error.Message);
        Assert.Contains("one-time code", error.Message);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public void The_pending_addresses_of_a_group_are_read()
    {
        var group = Sample.Json("""
            {"id":"g","properties":{"emailReceivers":[
              {"emailAddress":"new@example.com","verificationStatus":"VerificationPending"},
              {"emailAddress":"old@example.com","verificationStatus":"LegacyAllowed"},
              {"emailAddress":"plain@example.com"}]}}
            """);

        Assert.Equal(["new@example.com"], AutomationParser.Unverified(group).Emails);

        var rule = Sample.Json($$$"""{"id":"r","name":"n","properties":{"scopes":["{{{Account.Reference.Id}}}"],"actions":[{"actionGroupId":"g"}]}}""");
        var alert = AutomationParser.Alert(
            rule,
            Account.Reference.Id,
            new Dictionary<string, IReadOnlyList<string>> { ["g"] = ["new@example.com"] },
            new Dictionary<string, IReadOnlyList<string>> { ["g"] = ["new@example.com"] });

        Assert.Equal(["new@example.com"], alert!.Unverified);
    }

    [Fact]
    public async Task Other_alerts_that_use_the_same_group_are_named()
    {
        var arm = new FakeArm().Answer("/subscriptions/sub-1/providers/Microsoft.Insights/metricAlerts", $$$"""
            {"value":[
              {"id":"{{{RuleId}}}","name":"auto-jobs","properties":{"actions":[{"actionGroupId":"{{{GroupId}}}"}]}},
              {"id":"/other","name":"cpu","properties":{"actions":[{"actionGroupId":"{{{GroupId}}}"}]}},
              {"id":"/third","name":"disk","properties":{"actions":[{"actionGroupId":"/elsewhere"}]}}
            ]}
            """);

        Assert.Equal(["cpu"], await new AlertEditor(arm, new FakeWriter()).SharedWithAsync(Account, Alert()));
    }

    // ---- screens

    private sealed class FakeAlerts : IAlertEditor
    {
        public List<string> Done { get; } = [];

        public AlertSettings? Saved { get; private set; }

        public IReadOnlyList<string> Shared { get; set; } = [];

        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<string>> SharedWithAsync(AutomationDetails account, AlertInfo alert, CancellationToken cancellationToken = default) =>
            Task.FromResult(Shared);

        private Task Note(string what, AlertSettings? settings = null)
        {
            Done.Add(what);
            Saved = settings ?? Saved;
            return Failure is null ? Task.CompletedTask : Task.FromException(Failure);
        }

        public Task SaveAsync(AutomationDetails account, AlertInfo alert, AlertSettings next, CancellationToken cancellationToken = default) => Note("save", next);

        public Task CreateAsync(AutomationDetails account, AlertSettings settings, CancellationToken cancellationToken = default) => Note("create", settings);

        public Task TestEmailAsync(AutomationDetails account, AlertInfo alert, CancellationToken cancellationToken = default) => Note("test");
    }

    private static (AlertEditViewModel Model, FakeAlerts Editor, App App) Screen(AlertInfo? alert, FakeAlerts? editor = null)
    {
        var app = new App();
        editor ??= new FakeAlerts();
        return (new AlertEditViewModel(Account, alert, editor, app.Automation, app.Confirm, app.Navigator, NullLogger.Instance), editor, app);
    }

    [Fact]
    public async Task Saving_lists_the_changes_warns_about_off_and_shared_recipients_and_asks_first()
    {
        var (model, editor, app) = Screen(Alert(), new FakeAlerts { Shared = ["cpu"] });
        await model.ShownAsync();
        model.Enabled = false;
        model.Recipients = "b@example.com";
        app.Confirm.Answer = false;

        await model.SaveCommand.ExecuteAsync(null);

        var asked = Assert.Single(app.Confirm.Asked);
        Assert.Contains("Alert: On → Off", asked);
        Assert.Contains("a@example.com → b@example.com", asked);
        Assert.Contains("also changes who gets cpu", asked);
        Assert.Contains("no email when a run fails", asked);
        Assert.Empty(editor.Done);

        app.Confirm.Answer = true;
        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(["save"], editor.Done);
        Assert.False(editor.Saved!.Enabled);
    }

    [Fact]
    public async Task Nothing_changed_asks_nothing()
    {
        var (model, _, app) = Screen(Alert());

        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Nothing was changed.", model.Problem);
        Assert.Empty(app.Confirm.Asked);
    }

    [Fact]
    public async Task A_new_alert_starts_on_failures_and_says_what_it_creates()
    {
        var (model, editor, app) = Screen(null);
        Assert.True(model.IsNew);
        Assert.Equal(AlertResults.Failures, model.Selected.Value);

        await model.SaveCommand.ExecuteAsync(null);
        Assert.Contains("at least one", model.Problem);

        model.Recipients = "you@example.com";
        app.Confirm.Answer = true;
        await model.SaveCommand.ExecuteAsync(null);

        Assert.Equal(["create"], editor.Done);
        var asked = app.Confirm.Asked.Single();
        Assert.Contains("auto-jobs", asked);
        Assert.Contains("auto-alerts", asked);
        Assert.Contains("may charge", asked);
    }

    private static async Task<(AlertsViewModel Model, FakeAlerts Editor, App App)> Page(bool hasAlert, int? limit = null)
    {
        var app = new App
        {
            ReadAutomation = r => r.Subscription == Sample.First
                ? Account with { Reference = r, Alerts = hasAlert ? [Alert()] : [] }
                : new AutomationDetails(r, null, [], [], [], [], [], []),
        };
        var editor = new FakeAlerts();
        var model = new AlertsViewModel(app.Inventory, app.Automation, app.Navigator, editor, app.Confirm, null, app.Settings);
        await app.Inventory.RefreshAsync();
        if (limit is { } max)
        {
            await app.Automation.WhenIdleAsync();
            var id = app.Automation.Accounts.First(a => a.Reference.Subscription == Sample.First).Reference.Id;
            app.Settings.Update(s => s.Limits.Add(new AutomationLimits(id, 10, max)));
            await app.Automation.RefreshAsync();
        }

        await app.Automation.WhenIdleAsync();
        return (model, editor, app);
    }

    [Fact]
    public async Task An_alert_can_be_edited_and_tested_after_a_yes()
    {
        var (model, editor, app) = await Page(hasAlert: true);
        var card = model.Sections.Single(s => s.Title == "auto-jobs");
        Assert.Equal("Edit", card.CommandText);
        Assert.Equal("Test email", card.SecondCommandText);
        var test = (CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)card.SecondCommand!;
        app.Confirm.Answer = false;

        await test.ExecuteAsync(null);
        Assert.Empty(editor.Done);

        app.Confirm.Answer = true;
        await test.ExecuteAsync(null);

        Assert.Equal(["test"], editor.Done);
        Assert.Contains(model.Problems, p => p.Contains("Azure accepted the test"));
        Assert.True(model.IsIdle);
    }

    [Fact]
    public async Task An_account_with_the_runbook_and_no_alert_is_offered_one()
    {
        var (model, _, _) = await Page(hasAlert: false);

        var card = Assert.Single(model.Sections);

        Assert.Contains("no backup alert", card.Title);
        Assert.Equal("Create", card.CommandText);
        Assert.True(card.HasCommand);
    }

    [Fact]
    public async Task At_a_limit_of_no_alerts_none_can_be_created_and_the_card_says_why()
    {
        var (model, _, _) = await Page(hasAlert: false, limit: 0);

        var card = Assert.Single(model.Sections);

        Assert.False(card.HasCommand);
        Assert.Contains("limit of 0 alerts", card.Note);
    }
}
