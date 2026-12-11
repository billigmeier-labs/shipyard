using System.Net;
using Orders.Console.Integrations.Http;

namespace Orders.Console.Tests;

public sealed class EnvironmentProbeTests
{
    private static readonly ConsoleOptions Options = new() { ProdUrl = "https://prod.test", StagingUrl = "https://staging.test" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Integrations.EnvironmentHealth> Check(string environment, Func<HttpRequestMessage, HttpResponseMessage> reply, out FakeHandler handler)
    {
        handler = new FakeHandler(reply);
        var http = new HttpClient(handler);
        return new EnvironmentProbe(http, Options).CheckAsync(environment, Ct);
    }

    [Fact]
    public async Task Ready_with_version_and_commit()
    {
        var health = await Check("prod", r => r.RequestUri!.AbsolutePath == "/health/ready"
            ? FakeHandler.Text("Healthy", HttpStatusCode.OK)
            : FakeHandler.Json("""{ "version": "1.2.3", "commit": "abc123", "environment": "prod" }"""), out var handler);

        Assert.True(health.Ready);
        Assert.Equal("Ready", health.Detail);
        Assert.Equal("prod", health.Environment);
        Assert.Equal("https://prod.test", health.Url);
        Assert.Equal("1.2.3", health.Version);
        Assert.Equal("abc123", health.Commit);
        Assert.NotNull(health.Latency);
        Assert.Equal(["https://prod.test/health/ready", "https://prod.test/api/version"], handler.Requests.Select(r => r.RequestUri!.AbsoluteUri));
    }

    [Fact]
    public async Task Anything_but_prod_probes_staging()
    {
        var health = await Check("staging", _ => FakeHandler.Json("{}"), out var handler);

        Assert.Equal("https://staging.test", health.Url);
        Assert.Equal("staging.test", handler.Requests[0].RequestUri!.Host);
        Assert.Null(health.Version);
        Assert.Null(health.Commit);
    }

    [Fact]
    public async Task Not_ready_says_the_status_code_and_still_reads_the_version()
    {
        var health = await Check("prod", r => r.RequestUri!.AbsolutePath == "/health/ready"
            ? FakeHandler.Text("Unhealthy", HttpStatusCode.ServiceUnavailable)
            : FakeHandler.Json("""{ "version": "9", "commit": "c" }"""), out _);

        Assert.False(health.Ready);
        Assert.Equal("Not ready (503)", health.Detail);
        Assert.Equal("9", health.Version);
    }

    [Fact]
    public async Task A_version_error_status_leaves_version_empty_but_ready()
    {
        var health = await Check("prod", r => r.RequestUri!.AbsolutePath == "/health/ready"
            ? FakeHandler.Text("ok", HttpStatusCode.OK)
            : FakeHandler.Text("nope", HttpStatusCode.InternalServerError), out _);

        Assert.True(health.Ready);
        Assert.Null(health.Version);
    }

    [Fact]
    public async Task Malformed_version_json_is_ignored()
    {
        var health = await Check("prod", r => r.RequestUri!.AbsolutePath == "/health/ready"
            ? FakeHandler.Text("ok", HttpStatusCode.OK)
            : FakeHandler.Json("{ not json"), out _);

        Assert.True(health.Ready);
        Assert.Equal("Ready", health.Detail);
        Assert.Null(health.Version);
        Assert.Null(health.Commit);
    }

    [Fact]
    public async Task Version_json_without_the_fields_gives_nulls()
    {
        var health = await Check("prod", r => r.RequestUri!.AbsolutePath == "/health/ready"
            ? FakeHandler.Text("ok", HttpStatusCode.OK)
            : FakeHandler.Json("""{ "other": 1 }"""), out _);

        Assert.True(health.Ready);
        Assert.Null(health.Version);
        Assert.Null(health.Commit);
    }

    [Fact]
    public async Task A_failing_version_call_does_not_fail_readiness()
    {
        var health = await Check("prod", r => r.RequestUri!.AbsolutePath == "/health/ready"
            ? FakeHandler.Text("ok", HttpStatusCode.OK)
            : throw new HttpRequestException("reset"), out _);

        Assert.True(health.Ready);
        Assert.Null(health.Version);
    }

    [Fact]
    public async Task A_timeout_on_the_version_call_does_not_fail_readiness()
    {
        var health = await Check("prod", r => r.RequestUri!.AbsolutePath == "/health/ready"
            ? FakeHandler.Text("ok", HttpStatusCode.OK)
            : throw new TaskCanceledException("timed out"), out _);

        Assert.True(health.Ready);
    }

    [Fact]
    public async Task An_unreachable_host_is_reported_not_thrown()
    {
        var health = await Check("prod", _ => throw new HttpRequestException("connection refused"), out _);

        Assert.False(health.Ready);
        Assert.Equal("Unreachable: connection refused", health.Detail);
        Assert.Null(health.Latency);
        Assert.Null(health.Version);
    }

    [Fact]
    public async Task A_timeout_on_the_readiness_call_is_reported_as_unreachable()
    {
        var health = await Check("prod", _ => throw new TaskCanceledException("timed out"), out _);

        Assert.False(health.Ready);
        Assert.StartsWith("Unreachable:", health.Detail, StringComparison.Ordinal);
    }
}
