using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Orders.Console.Api;
using Orders.Console.Integrations;

namespace Orders.Console.Tests;

public sealed class ConsoleApiTests : IDisposable
{
    private readonly PageFactory _factory = new();
    private readonly HttpClient _client;

    public ConsoleApiTests() => _client = _factory.CreateClient();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> PostAsync(string url, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }) };
        request.Headers.Add(ConsoleApi.ActionHeader, "1");
        return await _client.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct));

    [Fact]
    public async Task The_read_endpoints_describe_the_scenarios_the_run_the_events_and_the_status()
    {
        var scenarios = await _client.GetFromJsonAsync<JsonElement>("/api/scenarios", Ct);
        Assert.Contains(scenarios.EnumerateArray(), s => s.GetProperty("id").GetString() == "tour" && s.GetProperty("tour").GetBoolean());
        Assert.All(scenarios.EnumerateArray(), s => Assert.NotEmpty(s.GetProperty("steps").EnumerateArray()));

        Assert.Equal(JsonValueKind.Null, (await _client.GetFromJsonAsync<JsonElement>("/api/run", Ct)).GetProperty("run").ValueKind);

        var status = await _client.GetFromJsonAsync<JsonElement>("/api/status", Ct);
        Assert.True(status.GetProperty("prod").GetProperty("value").GetProperty("ready").GetBoolean());

        Assert.Empty((await _client.GetFromJsonAsync<JsonElement>("/api/events", Ct)).EnumerateArray());
    }

    [Fact]
    public async Task The_events_endpoint_returns_the_newest_events_first_and_limits_the_count()
    {
        var store = _factory.Get<Orders.Console.Events.EventStore>();
        var at = _factory.Time.GetUtcNow();
        store.Add(Enumerable.Range(0, 5).Select(i => new Orders.Console.Domain.ConsoleEvent(at.AddSeconds(i), "issue.opened", $"issue#{i}")).ToList());

        var latest = await _client.GetFromJsonAsync<JsonElement>("/api/events?count=2", Ct);
        Assert.Equal(["issue#4", "issue#3"], latest.EnumerateArray().Select(e => e.GetProperty("subject").GetString()));

        // A count below one still returns one; a missing count returns everything up to the cap.
        Assert.Single((await _client.GetFromJsonAsync<JsonElement>("/api/events?count=0", Ct)).EnumerateArray());
        Assert.Equal(5, (await _client.GetFromJsonAsync<JsonElement>("/api/events", Ct)).GetArrayLength());
    }

    [Fact]
    public async Task A_scenario_can_be_started_refused_a_second_time_and_reset()
    {
        var started = await PostAsync("/api/scenarios/tour/start");
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var body = await JsonAsync(started);
        Assert.True(body.GetProperty("ok").GetBoolean());
        Assert.Equal("tour", body.GetProperty("run").GetProperty("scenarioId").GetString());

        var again = await PostAsync("/api/scenarios/tour/start");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("already running", await again.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var reset = await PostAsync("/api/scenarios/tour/reset");
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await _client.GetFromJsonAsync<JsonElement>("/api/run", Ct)).GetProperty("run").ValueKind);
    }

    [Fact]
    public async Task A_step_action_runs_and_its_output_is_returned()
    {
        var response = await PostAsync("/api/scenarios/tour/steps/issue/action");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Contains(body.GetProperty("lines").EnumerateArray(), l => l.GetProperty("text").GetString()!.StartsWith("Opened issue #", StringComparison.Ordinal));

        // Only a timed-out step can keep waiting, and a step that is already waiting has no button.
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("/api/scenarios/tour/steps/issue/extend")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("/api/scenarios/tour/steps/issue/action")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/api/scenarios/tour/reset")).StatusCode);
    }

    [Theory]
    [InlineData("/api/scenarios/nope/start")]
    [InlineData("/api/scenarios/nope/steps/issue/action")]
    [InlineData("/api/scenarios/nope/reset")]
    public async Task Unknown_scenarios_are_a_404_problem(string url)
    {
        var response = await PostAsync(url);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_feature_flag_can_be_turned_on_and_off()
    {
        var on = await JsonAsync(await PostAsync("/api/flags/searchV2", new FlagRequest(true)));
        Assert.Equal("searchV2 turned on", on.GetProperty("lines")[0].GetProperty("text").GetString());
        Assert.Contains(await _factory.Get<IFeatureFlagService>().GetFlagsAsync(Ct), f => f is { Name: "searchV2", Enabled: true });

        var off = await JsonAsync(await PostAsync("/api/flags/searchV2", new FlagRequest(false)));
        Assert.Equal("searchV2 turned off", off.GetProperty("lines")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Load_starts_with_defaults_clamps_the_duration_and_rejects_unknown_scenarios()
    {
        var load = _factory.Get<ILoadGenerator>();

        var defaults = await JsonAsync(await PostAsync("/api/load/start", new LoadRequest(null, null)));
        Assert.Equal("Load started: normal for 15 min", defaults.GetProperty("lines")[0].GetProperty("text").GetString());

        var clamped = await JsonAsync(await PostAsync("/api/load/start", new LoadRequest("  PEAK ", 999)));
        Assert.Equal("Load started: peak for 120 min", clamped.GetProperty("lines")[0].GetProperty("text").GetString());
        Assert.Equal("peak", (await load.GetStatusAsync(Ct)).Scenario);

        var shortest = await JsonAsync(await PostAsync("/api/load/start", new LoadRequest("soak", 0)));
        Assert.Equal("Load started: soak for 1 min", shortest.GetProperty("lines")[0].GetProperty("text").GetString());

        var unknown = await PostAsync("/api/load/start", new LoadRequest("tsunami", 5));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("Unknown load scenario 'tsunami'", await unknown.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/api/load/stop")).StatusCode);
        Assert.False((await load.GetStatusAsync(Ct)).Running);
    }
}
