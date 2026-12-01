using System.Text;
using Scaler.Core.Cloud;

namespace Scaler.Tests;

public sealed class CloudTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Subscription = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public void Subscriptions_are_read_from_the_cli_answer()
    {
        var json = $$"""
            [
              { "id": "{{Subscription}}", "name": "Suscripción 1", "tenantId": "{{Tenant}}",
                "state": "Enabled", "user": { "name": "you@example.com", "type": "user" } }
            ]
            """;

        var subscription = Assert.Single(AzureCliSubscriptionSource.Parse(json));

        Assert.Equal(Subscription, subscription.Id);
        Assert.Equal("Suscripción 1", subscription.Name);
        Assert.Equal("you@example.com", subscription.User);
        Assert.True(subscription.IsEnabled);
        Assert.Equal($"az login --tenant {Tenant}", subscription.SignInCommand);
    }

    [Theory]
    [InlineData("N/A(tenant level account)", Tenant, Tenant)]
    [InlineData("Not a subscription ID", "abc", Tenant)]
    [InlineData("Tenant is not an ID", Subscription, "x & calc")]
    public void Entries_that_are_not_subscriptions_are_left_out(string name, string id, string tenant)
    {
        var json = $$"""[ { "id": "{{id}}", "name": "{{name}}", "tenantId": "{{tenant}}", "state": "Enabled" } ]""";

        Assert.Empty(AzureCliSubscriptionSource.Parse(json));
    }

    [Fact]
    public void Missing_fields_do_not_fail()
    {
        var json = $$"""[ { "id": "{{Subscription}}", "tenantId": "{{Tenant}}" } ]""";

        var subscription = Assert.Single(AzureCliSubscriptionSource.Parse(json));

        Assert.Equal("", subscription.User);
        Assert.False(subscription.IsEnabled);
    }

    [Fact]
    public void Accented_names_survive_both_encodings()
    {
        Assert.Equal("Suscripción", AzureCliSubscriptionSource.Decode(Encoding.UTF8.GetBytes("Suscripción")));
        Assert.Equal("Suscripción", AzureCliSubscriptionSource.Decode(Encoding.Latin1.GetBytes("Suscripción")));
    }

    [Fact]
    public void The_cli_is_only_taken_from_absolute_folders()
    {
        var asked = new List<string>();

        var found = AzureCliSubscriptionSource.FindCli(
            @".;tools;""C:\Program Files\Cli"";D:\other",
            path =>
            {
                asked.Add(path);
                return path.StartsWith(@"C:\", StringComparison.Ordinal);
            });

        Assert.Equal(@"C:\Program Files\Cli\az.cmd", found);
        Assert.All(asked, path => Assert.True(Path.IsPathFullyQualified(path)));
        Assert.Null(AzureCliSubscriptionSource.FindCli(null, _ => true));
    }

    [Fact]
    public void Apps_sharing_a_plan_are_counted_together()
    {
        static AppServiceInfo App(string name) => new("s", "g", name, "plan", "B1 Basic", 0, "Running");

        var counted = AppServices.CountPerPlan(
        [
            (App("one"), "/plans/shared"),
            (App("two"), "/Plans/Shared"),
            (App("three"), "/plans/own"),
            (App("unknown"), ""),
        ]);

        Assert.Equal([2, 2, 1, 0], counted.Select(a => a.AppsOnPlan));
    }

    [Theory]
    [InlineData("Basic", false, DatabaseModel.Dtu)]
    [InlineData("Standard", false, DatabaseModel.Dtu)]
    [InlineData("premium", false, DatabaseModel.Dtu)]
    [InlineData("GeneralPurpose", false, DatabaseModel.VCore)]
    [InlineData("Hyperscale", false, DatabaseModel.VCore)]
    [InlineData("BusinessCritical", false, DatabaseModel.VCore)]
    [InlineData("Standard", true, DatabaseModel.ElasticPool)]
    [InlineData("DataWarehouse", false, DatabaseModel.Other)]
    [InlineData(null, false, DatabaseModel.Other)]
    public void Only_single_dtu_databases_can_be_scheduled(string? tier, bool pooled, DatabaseModel expected)
    {
        var model = DatabaseRules.ModelOf(tier, pooled);
        var database = new SqlDatabaseInfo("s", "g", "server", "db", model, tier ?? "", "", null, null, "");

        Assert.Equal(expected, model);
        Assert.Equal(expected == DatabaseModel.Dtu, database.CanBeScheduled);
    }

    [Theory]
    [InlineData(2147483648L, "2 GB")]
    [InlineData(524288000L, "500 MB")]
    [InlineData(1610612736L, "1.5 GB")]
    public void Sizes_are_shown_like_in_the_portal(long bytes, string expected) =>
        Assert.Equal(expected, DatabaseRules.FormatSize(bytes));
}
