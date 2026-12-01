using Scaler.Core.Cloud;
using Scaler.Wpf.ViewModels;
using static Scaler.Tests.Sample;

namespace Scaler.Tests;

public sealed class AddAccountTests
{
    private const string Default = "55555555-5555-5555-5555-555555555555";

    /// <summary>A CLI that lists the first sample subscription, and the second after a sign-in.</summary>
    private static (AzureCliLogin Login, FakeCliRunner Cli, FakeSource Accounts) Create(string show = Default)
    {
        var accounts = new FakeSource { Answer = new(true, [First]) };
        var cli = new FakeCliRunner();
        cli.Answer = arguments =>
        {
            if (arguments.StartsWith("login", StringComparison.Ordinal))
            {
                accounts.Answer = new(true, [First, Second]);
            }

            return new CliRun(0, arguments.StartsWith("account show", StringComparison.Ordinal) ? $"{show}\r\n" : "", []);
        };
        return (new AzureCliLogin(cli, accounts), cli, accounts);
    }

    [Fact]
    public async Task Signs_in_without_the_question_or_the_windows_account_window()
    {
        var (login, cli, _) = Create();

        var result = await login.LoginAsync();

        Assert.True(result.Succeeded);
        Assert.Null(result.Problem);
        Assert.Equal([Second], result.Added);
        var run = cli.Runs.Single(r => r.Arguments == "login --output none");
        Assert.Equal("off", run.Environment!["AZURE_CORE_LOGIN_EXPERIENCE_V2"]);
        Assert.Equal("false", run.Environment["AZURE_CORE_ENABLE_BROKER_ON_WINDOWS"]);
    }

    [Fact]
    public async Task Puts_the_default_subscription_back()
    {
        var (login, cli, _) = Create();

        await login.LoginAsync();

        Assert.Equal(
            ["account show --query id --output tsv", "login --output none", $"account set --subscription {Default}"],
            cli.Runs.Select(r => r.Arguments));
        // The settings of the sign-in apply to nothing else.
        Assert.All(cli.Runs.Where(r => r.Arguments.StartsWith("account", StringComparison.Ordinal)),
            r => Assert.Null(r.Environment));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an id & del *")]
    public async Task Sends_nothing_back_that_is_not_an_id(string show)
    {
        var (login, cli, _) = Create(show);

        await login.LoginAsync();

        Assert.DoesNotContain(cli.Runs, r => r.Arguments.StartsWith("account set", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Says_when_the_default_could_not_be_put_back()
    {
        var (login, cli, _) = Create();
        var answer = cli.Answer;
        cli.Answer = a => a.StartsWith("account set", StringComparison.Ordinal) ? new CliRun(1, "", []) : answer(a);

        var result = await login.LoginAsync();

        Assert.True(result.Succeeded);
        Assert.Contains("could not be put back", result.Problem);
    }

    [Fact]
    public async Task A_failed_sign_in_gives_the_reason_and_changes_nothing_else()
    {
        var (login, cli, _) = Create();
        cli.Answer = a => a.StartsWith("login", StringComparison.Ordinal)
            ? new CliRun(1, "", ["WARNING: something", "ERROR: No subscriptions found for someone."])
            : new CliRun(0, Default, []);

        var result = await login.LoginAsync();

        Assert.False(result.Succeeded);
        Assert.Equal("The Azure CLI sign-in failed: No subscriptions found for someone.", result.Problem);
        Assert.DoesNotContain(cli.Runs, r => r.Arguments.StartsWith("account set", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Passes_on_the_code_to_type_when_no_browser_opens()
    {
        var (login, cli, _) = Create();
        const string Line = "WARNING: To sign in, open https://microsoft.com/devicelogin and enter the code ABC123.";
        cli.Answer = a => new CliRun(0, "", a.StartsWith("login", StringComparison.Ordinal) ? ["WARNING: other", Line] : []);
        var reports = new Reports();

        await login.LoginAsync(reports);

        Assert.Equal([Line["WARNING: ".Length..]], reports.Lines);
    }

    [Fact]
    public async Task Does_nothing_without_the_cli()
    {
        var (login, cli, accounts) = Create();
        accounts.Answer = new(false, [], "not found");

        var result = await login.LoginAsync();

        Assert.False(result.Succeeded);
        Assert.Empty(cli.Runs);
    }

    [Fact]
    public async Task The_runner_passes_the_variables_and_collects_what_is_printed()
    {
        using var folder = new TemporaryFolder();
        var script = folder.File("az.cmd");
        File.WriteAllText(script, "@echo off\r\necho out %1 %SCALER_TEST%\r\necho first>&2\r\necho second>&2\r\nexit /b 3\r\n");
        var seen = new List<string>();

        var run = await new CliRunner(() => script).RunAsync(
            "login", new Dictionary<string, string> { ["SCALER_TEST"] = "set" }, seen.Add);

        Assert.Equal(3, run!.ExitCode);
        Assert.Equal("out login set", run.Output.Trim());
        Assert.Equal(["first", "second"], run.Errors);
        Assert.Equal(run.Errors, seen);
    }

    [Fact]
    public async Task The_runner_stops_the_cli_when_cancelled()
    {
        using var folder = new TemporaryFolder();
        var script = folder.File("az.cmd");
        File.WriteAllText(script, "@echo off\r\n%SystemRoot%\\System32\\ping.exe -n 60 127.0.0.1 >nul\r\n");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new CliRunner(() => script).RunAsync("login", cancellationToken: cancel.Token));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task The_runner_says_when_there_is_no_cli() =>
        Assert.Null(await new CliRunner(() => null).RunAsync("version"));

    [Fact]
    public async Task The_button_is_offered_only_with_the_cli_installed()
    {
        var app = new App();
        app.CliLocator.Installed = false;

        await app.SignIn.ShownAsync();

        Assert.False(app.AddAccount.IsAvailable);

        app.CliLocator.Installed = true;
        await app.SignIn.ShownAsync();

        Assert.True(app.AddAccount.IsAvailable);
    }

    [Fact]
    public async Task A_new_account_appears_on_the_sign_in_screen_and_is_read()
    {
        var app = new App();
        app.Cli.Answer = new(true, [First]);
        await app.SignIn.ShownAsync();
        app.CliLogin.Answer = _ =>
        {
            app.Cli.Answer = new(true, [First, Second]);
            return Task.FromResult(new CliLoginResult(true) { Added = [Second] });
        };

        await app.AddAccount.AddCommand.ExecuteAsync(null);

        Assert.Contains(app.SignIn.Tenants, t => t.TenantId == TenantTwo && t.Result == "Azure CLI");
        Assert.Equal($"Added {Second.Name} ({Second.User}).", app.AddAccount.Message);
        Assert.Equal(1, app.Source.Calls);
        Assert.False(app.AddAccount.IsBusy);
    }

    [Fact]
    public async Task A_failure_is_shown_and_nothing_is_read_again()
    {
        var app = new App();
        app.CliLogin.Answer = _ => Task.FromResult(new CliLoginResult(false, "It failed."));

        await app.AddAccount.AddCommand.ExecuteAsync(null);

        Assert.Equal("It failed.", app.AddAccount.Message);
        Assert.Equal(0, app.Source.Calls);
        Assert.False(app.AddAccount.IsBusy);
    }

    [Fact]
    public async Task A_waiting_sign_in_can_be_cancelled()
    {
        var app = new App();
        var never = new TaskCompletionSource<CliLoginResult>();
        app.CliLogin.Answer = _ => never.Task;
        AddAccountViewModel model = app.AddAccount;
        var running = model.AddCommand.ExecuteAsync(null);
        Assert.True(model.IsBusy);

        model.CancelCommand.Execute(null);
        await running;

        Assert.False(model.IsBusy);
        Assert.Equal("The sign-in was cancelled.", model.Message);
    }
}
