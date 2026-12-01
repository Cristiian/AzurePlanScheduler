using System.Net;
using Azure.Core;
using Azure.Identity;
using Scaler.Core.Cloud;

namespace Scaler.Tests;

public sealed class ArmTests
{
    private static ArmRest Arm(FakeHttp http, TokenCredential? credential = null) =>
        new(new HttpClient(http), new FakeCredentials(credential));

    [Fact]
    public async Task Pages_are_followed_with_the_token_and_only_reads_are_sent()
    {
        var http = new FakeHttp((request, _) => request.RequestUri!.Query.Contains("page=2")
            ? (HttpStatusCode.OK, """{"value":[{"name":"two"}]}""")
            : (HttpStatusCode.OK, """{"value":[{"name":"one"}],"nextLink":"https://management.azure.com/things?page=2"}"""));

        var items = await Arm(http).ListAsync(Sample.First, "/things?api-version=1");

        Assert.Equal(["one", "two"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.All(http.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        // Reusing a token is the credential's job; here every request must carry one.
        Assert.Equal(["token-1", "token-2"], http.Requests.Select(r => r.Token));
    }

    [Theory]
    [InlineData("https://elsewhere.example.com/things")]
    [InlineData("http://management.azure.com/things")]
    [InlineData("https://management.azure.com.example.com/things")]
    [InlineData("https://management.azure.com:8443/things")]
    [InlineData("/relative")]
    public async Task The_token_is_never_sent_outside_azure(string next)
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, $$"""{"value":[],"nextLink":"{{next}}"}"""));

        await Assert.ThrowsAsync<ArmRequestException>(() => Arm(http).ListAsync(Sample.First, "/things"));

        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("https://elsewhere.example.com/x")]
    [InlineData("//elsewhere.example.com/x")]
    [InlineData("things")]
    public async Task Only_a_path_can_be_asked_for(string path)
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAsync<ArgumentException>(() => Arm(http).GetAsync(Sample.First, path));

        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Azure_errors_keep_their_status_and_code()
    {
        var http = new FakeHttp((_, _) =>
            (HttpStatusCode.Forbidden, """{"error":{"code":"AuthorizationFailed","message":"no"}}"""));

        var error = await Assert.ThrowsAsync<ArmRequestException>(() => Arm(http).GetAsync(Sample.First, "/x"));

        Assert.Equal(403, error.Status);
        Assert.Equal("AuthorizationFailed", error.Code);
        Assert.Equal("no permission.", CloudErrors.Explain(error));
    }

    [Fact]
    public async Task A_busy_answer_is_retried()
    {
        var calls = 0;
        var http = new FakeHttp((_, _) => ++calls < 3
            ? (HttpStatusCode.TooManyRequests, "")
            : (HttpStatusCode.OK, """{"name":"done"}"""))
        {
            RetryAfter = TimeSpan.Zero,
        };

        var answer = await Arm(http).GetAsync(Sample.First, "/x");

        Assert.Equal("done", answer.GetProperty("name").GetString());
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task A_missing_session_sends_nothing()
    {
        var http = new FakeHttp((_, _) => (HttpStatusCode.OK, "{}"));
        var credential = new FakeCredential { Failure = new CredentialUnavailableException("run az login") };

        var error = await Assert.ThrowsAsync<CredentialUnavailableException>(
            () => Arm(http, credential).GetAsync(Sample.First, "/x"));

        Assert.Empty(http.Requests);
        Assert.True(CloudErrors.IsSignIn(error));
    }

    [Fact]
    public async Task Tokens_are_reused_until_shortly_before_they_expire()
    {
        var inner = new FakeCredential();
        var clock = new FixedClock(inner.Now);
        var cached = new CachedTokenCredential(inner, clock);
        var request = new TokenRequestContext(["scope"]);

        var first = await cached.GetTokenAsync(request, default);
        var again = await cached.GetTokenAsync(request, default);
        await cached.GetTokenAsync(new TokenRequestContext(["other"]), default);
        clock.Now += TimeSpan.FromMinutes(56);
        inner.Now = clock.Now;
        var renewed = await cached.GetTokenAsync(request, default);

        Assert.Equal(first.Token, again.Token);
        Assert.NotEqual(first.Token, renewed.Token);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task A_claims_challenge_gets_a_new_token()
    {
        var inner = new FakeCredential();
        var cached = new CachedTokenCredential(inner, new FixedClock(inner.Now));

        await cached.GetTokenAsync(new TokenRequestContext(["scope"]), default);
        await cached.GetTokenAsync(new TokenRequestContext(["scope"], claims: "{}"), default);

        Assert.Equal(2, inner.Calls);
    }
}
