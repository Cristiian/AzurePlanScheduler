using Microsoft.Extensions.Logging;
using Scaler.Core.Logging;

namespace Scaler.Tests;

public sealed class LoggingTests
{
    // Made-up values, shaped like the real ones.
    private const string FakeToken = "eyJ0eXAiOiJKV1QifQ.eyJhdWQiOiJ4In0.c2lnbmF0dXJl";

    [Theory]
    [InlineData("token " + FakeToken + " end", FakeToken)]
    [InlineData("Authorization: Bearer opaque-value-123", "opaque-value-123")]
    [InlineData("grant_type=x&client_secret=Abc~def.ghi&scope=y", "Abc~def.ghi")]
    [InlineData("{\"accessToken\": \"abc123\", \"x\": 1}", "abc123")]
    [InlineData("{\"client_secret\":\"with\\\"quote-tail\"}", "quote-tail")]
    [InlineData("https://x.blob.core.windows.net/a?sv=1&sig=abc%2Fdef", "abc%2Fdef")]
    [InlineData("password=hunter2", "hunter2")]
    public void Secrets_are_removed(string text, string secret)
    {
        var clean = SecretRedactor.Redact(text);

        Assert.DoesNotContain(secret, clean);
        Assert.Contains("[redacted]", clean);
    }

    [Theory]
    [InlineData("Scaled plan my-app-plan to B1 (200)")]
    [InlineData("GET /subscriptions/abc/resourceGroups/my-app-rg?api-version=2023-12-01")]
    public void Ordinary_text_is_unchanged(string text) =>
        Assert.Equal(text, SecretRedactor.Redact(text));

    [Fact]
    public void The_log_file_gets_the_message_and_error_without_secrets()
    {
        using var folder = new TemporaryFolder();
        using var provider = new FileLoggerProvider(folder.Path);
        var log = provider.CreateLogger("Test");

        log.LogError(
            new InvalidOperationException("Bearer secret-in-error"),
            "Request failed with client_secret={Value}",
            "secret-in-message");

        var text = File.ReadAllText(Assert.Single(Directory.GetFiles(folder.Path, "app-*.log")));
        Assert.Contains("Request failed", text);
        Assert.Contains(nameof(InvalidOperationException), text);
        Assert.DoesNotContain("secret-in-error", text);
        Assert.DoesNotContain("secret-in-message", text);
    }

    [Fact]
    public void Old_log_files_are_removed()
    {
        using var folder = new TemporaryFolder();
        var old = folder.File("app-20000101.log");
        File.WriteAllText(old, "old");
        var other = folder.File("notes.txt");
        File.WriteAllText(other, "keep");
        using var provider = new FileLoggerProvider(folder.Path);

        provider.CreateLogger("Test").LogInformation("new");

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void A_folder_that_cannot_be_written_does_not_throw()
    {
        using var folder = new TemporaryFolder();
        var blocked = folder.File("a-file");
        File.WriteAllText(blocked, "this is a file, so no folder can be created here");
        using var provider = new FileLoggerProvider(blocked);

        provider.CreateLogger("Test").LogInformation("ignored");
    }
}
