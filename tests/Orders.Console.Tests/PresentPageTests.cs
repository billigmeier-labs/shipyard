using System.Net;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Domain;
using Orders.Console.Events;
using Orders.Console.Integrations;
using Orders.Console.Scenarios;
using Orders.Console.Status;

namespace Orders.Console.Tests;

/// <summary>
/// The Present page, rendered through real requests while the engine moves a shipped scenario through its states.
/// Events are added to the store by hand (the collector is off) so every state is reached deterministically.
/// </summary>
public sealed class PresentPageTests : IDisposable
{
    private readonly SwitchConditions _conditions = new();
    private readonly PageFactory _factory;
    private readonly HttpClient _client;

    public PresentPageTests()
    {
        _factory = new PageFactory(s =>
        {
            s.AddSingleton<IConditionEvaluator>(_conditions);
            s.AddSingleton(sp => new HookedActions(ActivatorUtilities.CreateInstance<ScenarioActions>(sp)));
            s.AddSingleton<IScenarioActions>(sp => sp.GetRequiredService<HookedActions>());
        });
        _client = _factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ScenarioEngine Engine => _factory.Get<ScenarioEngine>();

    private HookedActions Actions => _factory.Get<HookedActions>();

    private string Var(string name) => Engine.Current!.Vars[name];

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private Task<string> Live(string query = "") => _client.GetStringAsync("/present?handler=Live" + query, Ct);

    private void Emit(string kind, string subject, string? detail = null, string? url = null) =>
        _factory.Get<EventStore>().Add(new ConsoleEvent(_factory.Time.GetUtcNow(), kind, subject, detail, url));

    private async Task TickAsync(int seconds = 1)
    {
        _factory.Time.Advance(TimeSpan.FromSeconds(seconds));
        await Engine.TickAsync(Ct);
    }

    private async Task ResetAsync() => Assert.True((await Engine.ResetAsync("tour", Ct)).Ok);

    [Fact]
    public async Task Before_a_run_the_first_step_offers_its_button_and_other_steps_wait()
    {
        var page = await _client.GetStringAsync("/present", Ct);

        Assert.Contains("data-run-state=\"idle\"", page, StringComparison.Ordinal);
        Assert.Contains("Not started.", page, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"step-action\"", page, StringComparison.Ordinal);
        Assert.Contains("Create the demo issue", page, StringComparison.Ordinal);
        Assert.Contains("Nothing yet.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"view-back\"", page, StringComparison.Ordinal);

        var middle = await Live("&view=checks");
        Assert.Contains("Waits for the steps before it.", middle, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"step-action\"", middle, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"view-back\"", middle, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"view-next\"", middle, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"view-follow\"", middle, StringComparison.Ordinal);

        var last = await Live("&view=monitor");
        Assert.DoesNotContain("data-testid=\"view-next\"", last, StringComparison.Ordinal);

        // A view that names no step falls back to the active one.
        Assert.Contains("data-focus-step=\"issue\"", await Live("&view=nope"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_scenario_is_a_404_for_the_page_and_its_live_view()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/present?scenario=nope", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/present?handler=Live&scenario=nope", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_step_shows_Working_while_its_action_runs()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Actions.Before = async _ =>
        {
            entered.SetResult();
            await release.Task;
        };

        var running = Engine.RunActionAsync("tour", "issue", Ct);
        await entered.Task;
        var page = await Live();
        Actions.Before = null;
        release.SetResult();

        Assert.Contains("data-step-state=\"running\"", page, StringComparison.Ordinal);
        Assert.Contains("Working…", page, StringComparison.Ordinal);
        Assert.True((await running).Ok);
        await ResetAsync();
    }

    [Fact]
    public async Task A_failed_action_offers_to_try_again()
    {
        Actions.Before = _ => throw new InvalidOperationException("GitHub said no");

        var result = await Engine.RunActionAsync("tour", "issue", Ct);
        var page = await Live();

        Assert.False(result.Ok);
        Assert.Contains("data-run-state=\"failed\"", page, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"step-message\"", page, StringComparison.Ordinal);
        Assert.Contains("GitHub said no", page, StringComparison.Ordinal);
        Assert.Contains("Try again: Create the demo issue", page, StringComparison.Ordinal);
        Actions.Before = null;
        await ResetAsync();
    }

    [Fact]
    public async Task A_step_that_times_out_can_keep_waiting()
    {
        await Engine.RunActionAsync("tour", "issue", Ct);

        await TickAsync(121);
        var page = await Live();

        Assert.Contains("data-step-state=\"timedout\"", page, StringComparison.Ordinal);
        Assert.Contains(">Timed out<", page, StringComparison.Ordinal);
        Assert.Contains("Keep waiting another 120 s", page, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"step-extend\"", page, StringComparison.Ordinal);
        await ResetAsync();
    }

    [Fact]
    public async Task A_step_the_triager_hands_to_a_person_fails_the_run()
    {
        await Engine.RunActionAsync("tour", "issue", Ct);
        var issue = $"issue#{Var("issue")}";
        Emit(EventKinds.IssueOpened, issue, "shipyard-automation: Add a low-stock products endpoint");
        Emit(EventKinds.IssueLabeled, issue, "needs-human");
        await TickAsync();

        var page = await Live();

        Assert.Contains("data-run-state=\"failed\"", page, StringComparison.Ordinal);
        Assert.Contains("Triage sent it to a human instead", page, StringComparison.Ordinal);
        Assert.Contains("Failed", page, StringComparison.Ordinal);
        await ResetAsync();
    }

    [Fact]
    public async Task The_tour_renders_at_every_stage_from_the_first_click_to_the_last_step()
    {
        // Step 1 waits for the issue to be recorded.
        await Engine.RunActionAsync("tour", "issue", Ct);
        await TickAsync(30);
        var waiting = await Live();
        Assert.Contains("Still waiting", waiting, StringComparison.Ordinal);
        Assert.Contains("30 s of 120 s", waiting, StringComparison.Ordinal);
        Assert.Contains("data-wait-satisfied=\"false\"", waiting, StringComparison.Ordinal);
        Assert.Contains($"Issue #{Var("issue")}", waiting, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"run-pr\"", waiting, StringComparison.Ordinal);
        Assert.Contains("data-stage=\"issue\"", waiting, StringComparison.Ordinal);

        // Another scenario cannot start while this one holds the lock.
        var locked = await Live("&scenario=scoreboard");
        Assert.Contains("data-testid=\"run-locked\"", locked, StringComparison.Ordinal);
        Assert.Contains("Another scenario is running.", locked, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"scenario-reset\"", locked, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"step-action\"", locked, StringComparison.Ordinal);

        var issue = $"issue#{Var("issue")}";
        Emit(EventKinds.IssueOpened, issue, "shipyard-automation: Add a low-stock products endpoint");
        await TickAsync();
        var done = await Live("&view=issue");
        Assert.Contains("class=\"status-box ok\"", done, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"step-output-issue\"", done, StringComparison.Ordinal);
        Assert.Contains($"Opened issue #{Var("issue")}", done, StringComparison.Ordinal);

        Emit(EventKinds.IssueLabeled, issue, "agent");
        Emit(EventKinds.PrOpened, "pr#57", $"claude[bot]: feat: low stock (closes #{Var("issue")})");
        await TickAsync();
        Assert.Equal("57", Var("pr"));
        var linked = await Live();
        Assert.Contains("data-testid=\"run-pr\"", linked, StringComparison.Ordinal);
        Assert.Contains("href=\"#\"", linked, StringComparison.Ordinal);
        Assert.Contains("Preview pr-57", linked, StringComparison.Ordinal);

        Emit(EventKinds.CheckCompleted, "pr#57", "ci-ok: success");
        await TickAsync();
        var partial = await Live();
        Assert.Contains("data-wait-satisfied=\"true\"", partial, StringComparison.Ordinal);
        Assert.Contains("data-wait-satisfied=\"false\"", partial, StringComparison.Ordinal);

        Emit(EventKinds.CheckCompleted, "pr#57", "ai-review: success");
        Emit(EventKinds.PreviewUp, "pr#57", "pr-57.demo.joshb.app");
        Emit(EventKinds.PrMerged, "pr#57", "merged by the merge queue");
        Emit(EventKinds.DeploySucceeded, "staging", "main: feat: low stock (#57)");
        Emit(EventKinds.DeploySucceeded, "prod", "main: feat: low stock (#57)");
        await TickAsync();
        Assert.Equal("traffic", Engine.Current!.ActiveStepId);

        // The traffic step offers its button and shows production's live numbers.
        var traffic = await Live();
        Assert.Contains("data-testid=\"step-action\"", traffic, StringComparison.Ordinal);
        Assert.Contains("Start a few minutes of normal load", traffic, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"live-traffic\"", traffic, StringComparison.Ordinal);
        Assert.Contains("Production", traffic, StringComparison.Ordinal);
        Assert.Contains("Staging", traffic, StringComparison.Ordinal);

        await Engine.RunActionAsync("tour", "traffic", Ct);
        _conditions.AlarmsOk = true;
        await TickAsync(5);

        var finished = await Live();
        Assert.Contains("data-run-state=\"completed\"", finished, StringComparison.Ordinal);
        Assert.Contains("ended ", finished, StringComparison.Ordinal);

        // Every step can be looked at on its own once the run is over.
        foreach (var step in Engine.Current!.Steps)
        {
            var view = await Live($"&view={step.Id}");
            Assert.Contains($"data-focus-step=\"{step.Id}\"", view, StringComparison.Ordinal);
            Assert.Contains("data-step-state=\"done\"", view, StringComparison.Ordinal);
        }

        await ResetAsync();
        Assert.Contains("data-run-state=\"idle\"", await Live(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_traffic_step_shows_why_when_traffic_cannot_be_read()
    {
        var monitoring = Substitute.For<IMonitoringService>();
        monitoring.GetTrafficAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("the load balancer is unreachable"));
        using var factory = new PageFactory(s => s.AddSingleton(monitoring));
        using var client = factory.CreateClient();

        var page = await client.GetStringAsync("/present?handler=Live&view=traffic", Ct);

        Assert.Contains("data-testid=\"panel-error\"", page, StringComparison.Ordinal);
        Assert.Contains("the load balancer is unreachable", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_scoreboard_scenario_shows_the_scoreboard_the_past_runs_and_the_teardown_command()
    {
        using var factory = new PageFactory();
        using var client = factory.CreateClient();
        var engine = factory.Get<ScenarioEngine>();

        Assert.True((await engine.RunActionAsync("scoreboard", "show", Ct)).Ok);
        var board = await client.GetStringAsync("/present?handler=Live&scenario=scoreboard&view=show", Ct);
        Assert.Contains("data-testid=\"scoreboard\"", board, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"scoreboard-saved\"", board, StringComparison.Ordinal);
        Assert.Contains("data-score-pass=\"true\"", board, StringComparison.Ordinal);
        Assert.Contains("data-score-pass=\"false\"", board, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"ci-jobs\"", board, StringComparison.Ordinal);
        Assert.Contains("class=\"pill pill-ok small\">met<", board, StringComparison.Ordinal);
        Assert.Contains("class=\"pill pill-bad small\">missed<", board, StringComparison.Ordinal);

        Assert.True((await engine.RunActionAsync("scoreboard", "past", Ct)).Ok);
        var past = await client.GetStringAsync("/present?handler=Live&scenario=scoreboard&view=past", Ct);
        Assert.Contains("data-testid=\"past-runs\"", past, StringComparison.Ordinal);
        Assert.Contains("data-past-run=\"6\"", past, StringComparison.Ordinal);
        Assert.Contains("data-past-run=\"5\"", past, StringComparison.Ordinal);

        var teardown = await client.GetStringAsync("/present?handler=Live&scenario=scoreboard&view=teardown", Ct);
        Assert.Contains("data-testid=\"step-command\"", teardown, StringComparison.Ordinal);
        Assert.Contains("just env down", teardown, StringComparison.Ordinal);
        Assert.Contains("What is Teardown?", teardown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scoreboard_that_could_not_be_saved_says_why_and_an_empty_history_says_so()
    {
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).Returns((string?)null);
        runs.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        using var factory = new PageFactory(s => s.AddSingleton(runs));
        using var client = factory.CreateClient();
        var engine = factory.Get<ScenarioEngine>();

        await engine.RunActionAsync("scoreboard", "show", Ct);
        var board = await client.GetStringAsync("/present?handler=Live&scenario=scoreboard&view=show", Ct);
        Assert.Contains("data-testid=\"scoreboard-not-saved\"", board, StringComparison.Ordinal);
        Assert.Contains("Not saved: the demo run number is unknown", board, StringComparison.Ordinal);
        Assert.Contains("Demo run unknown", board, StringComparison.Ordinal);

        await engine.RunActionAsync("scoreboard", "past", Ct);
        var past = await client.GetStringAsync("/present?handler=Live&scenario=scoreboard&view=past", Ct);
        Assert.Contains("No saved runs yet.", past, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Past_runs_with_missing_measures_leave_those_cells_blank()
    {
        var at = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        var sparse = new Orders.Console.Status.Scoreboard([new ScoreRow("ci-p90", "CI on a PR, p90", "3 min 2 s", "", "Under 5 min", true), new ScoreRow("run-cost", "Cost", "$4.00", "")], at);
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).Returns("9");
        runs.ListAsync(Arg.Any<CancellationToken>()).Returns([new RunSnapshotFile("2", at, System.Text.Json.JsonSerializer.Serialize(sparse, ScoreboardService.Json))]);
        using var factory = new PageFactory(s => s.AddSingleton(runs));
        using var client = factory.CreateClient();
        var engine = factory.Get<ScenarioEngine>();

        await engine.RunActionAsync("scoreboard", "show", Ct);
        await engine.RunActionAsync("scoreboard", "past", Ct);
        var past = await client.GetStringAsync("/present?handler=Live&scenario=scoreboard&view=past", Ct);

        Assert.Contains("data-past-run=\"2\"", past, StringComparison.Ordinal);
        Assert.Contains("3 min 2 s", past, StringComparison.Ordinal);
        Assert.Contains("Oct 1", past, StringComparison.Ordinal);
        Assert.Contains("class=\"pill pill-ok small\">met<", past, StringComparison.Ordinal);
    }
}
