using Microsoft.Extensions.Time.Testing;
using Orders.Console.Domain;
using Orders.Console.Integrations;
using Orders.Console.Integrations.Fakes;
using Orders.Console.Scenarios;
using Orders.Console.Status;

namespace Orders.Console.Tests;

/// <summary>Refusals, failures and limits in the scenario engine, catalog, matching and actions.</summary>
public sealed class ScenarioEdgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HashSet<string> Conditions = ["alarms-ok", "review-required"];

    private static ScenarioDefinition Scenario(string id, bool tour = false, params StepDefinition[] steps) => new()
    {
        Id = id,
        Title = id,
        Tour = tour,
        Steps = steps,
    };

    private static StepDefinition Step(string id, int timeout = 60, params WaitCondition[] wait) =>
        new() { Id = id, Title = id, TimeoutSeconds = timeout, Wait = wait };

    // ---- engine ----

    [Fact]
    public async Task Starting_a_scenario_that_is_already_running_is_refused()
    {
        var h = new EngineHarness(Defs.Flow());
        Assert.True((await h.Engine.StartAsync("flow", Ct)).Ok);

        var again = await h.Engine.StartAsync("flow", Ct);

        Assert.False(again.Ok);
        Assert.Equal(409, again.StatusCode);
        Assert.Contains("already running", again.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Running_an_action_in_an_unknown_scenario_is_a_404()
    {
        var h = new EngineHarness(Defs.Flow());

        var result = await h.Engine.RunActionAsync("nope", "issue", Ct);

        Assert.Equal(404, result.StatusCode);
    }

    [Fact]
    public async Task Resetting_an_unknown_scenario_is_a_404()
    {
        var h = new EngineHarness(Defs.Flow());

        var result = await h.Engine.ResetAsync("nope", Ct);

        Assert.Equal(404, result.StatusCode);
    }

    [Fact]
    public async Task Only_a_timed_out_step_can_keep_waiting()
    {
        var h = new EngineHarness(Defs.Flow());
        await h.Engine.RunActionAsync("flow", "issue", Ct);

        var result = await h.Engine.ExtendAsync("flow", "issue", Ct);

        Assert.Equal(409, result.StatusCode);
        Assert.Equal(409, (await h.Engine.ExtendAsync("flow", "no-such-step", Ct)).StatusCode);
        Assert.Equal(409, (await h.Engine.ExtendAsync("other", "issue", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_reset_action_that_throws_is_reported_and_the_rest_still_run()
    {
        var def = Defs.Flow() with { Reset = [Defs.Action("test.fail"), Defs.Action("test.cleanup")] };
        var h = new EngineHarness(def);
        await h.Engine.StartAsync("flow", Ct);

        var result = await h.Engine.ResetAsync("flow", Ct);

        Assert.True(result.Ok);
        Assert.Contains(result.Lines!, l => l.Text == "test.fail: failed (boom)");
        Assert.Contains(result.Lines!, l => l.Text == "test.cleanup: done");
        Assert.Null(h.Engine.Current);
    }

    [Fact]
    public async Task A_condition_whose_subject_is_not_known_yet_is_not_evaluated()
    {
        var wait = new WaitCondition { Condition = "review-required", Subject = "pr#{pr}", Description = "needs a review" };
        var def = Scenario("cond", true, Step("only", 60, wait));
        var h = new EngineHarness(def);
        h.Conditions.ReviewRequired = true;

        await h.Engine.StartAsync("cond", Ct);
        await h.TickAsync();

        Assert.Empty(h.Conditions.ReviewSubjects);
        Assert.Equal(StepStates.Waiting, h.State("only"));
    }

    [Fact]
    public async Task The_run_log_keeps_only_the_latest_200_lines()
    {
        var h = new EngineHarness(Defs.Flow());
        await h.Engine.RunActionAsync("flow", "issue", Ct);

        // Each time-out and "keep waiting" adds a line.
        for (var i = 0; i < 110; i++)
        {
            h.Time.Advance(TimeSpan.FromSeconds(61));
            await h.TickAsync();
            Assert.True((await h.Engine.ExtendAsync("flow", "issue", Ct)).Ok);
        }

        var log = h.Engine.Current!.Log;
        Assert.Equal(200, log.Count);
        Assert.Contains("Waiting another", log[^1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(log, l => l.Text.StartsWith("Started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_finished_run_does_not_hold_the_lock()
    {
        var h = new EngineHarness(Scenario("one", true, Step("s", 60, Defs.On(EventKinds.IssueOpened))));
        await h.Engine.StartAsync("one", Ct);
        Assert.True(h.Engine.Current!.HoldsLock);

        h.Emit(EventKinds.IssueOpened, "issue#1");
        await h.TickAsync();

        Assert.Equal(RunStates.Completed, h.Engine.Current!.State);
        Assert.False(h.Engine.Current.HoldsLock);
    }

    // ---- catalog ----

    [Fact]
    public void Validation_reports_duplicate_ids_tours_missing_steps_and_bad_timeouts()
    {
        var errors = ScenarioCatalog.Validate(
            [
                Scenario("a", true, Step("x")),
                Scenario("a", true, Step("x", 60), Step("x", 0)),
                Scenario("empty"),
            ],
            ScenarioActions.KnownKinds,
            Conditions);

        Assert.Contains("Scenario id 'a' is used more than once.", errors);
        Assert.Contains("Exactly one scenario must have \"tour\": true.", errors);
        Assert.Contains("empty: has no steps.", errors);
        Assert.Contains("a: step id 'x' is used more than once.", errors);
        Assert.Contains("a/x: timeoutSeconds must be positive.", errors);
    }

    [Fact]
    public void A_wait_needs_exactly_one_of_kind_or_condition()
    {
        var neither = new WaitCondition { Description = "neither" };
        var both = new WaitCondition { Kind = EventKinds.PrOpened, Condition = "alarms-ok", Description = "both" };

        var errors = ScenarioCatalog.Validate([Scenario("a", true, Step("s", 60, neither, both))], ScenarioActions.KnownKinds, Conditions);

        Assert.Contains("a/s: 'neither' needs exactly one of kind or condition.", errors);
        Assert.Contains("a/s: 'both' needs exactly one of kind or condition.", errors);
    }

    [Fact]
    public void A_scenario_file_that_is_not_valid_json_names_the_file()
    {
        var dir = Directory.CreateTempSubdirectory("scenarios");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "broken.json"), "{ \"id\": ");

            var ex = Assert.Throws<InvalidOperationException>(() => ScenarioCatalog.LoadDirectory(dir.FullName));

            Assert.StartsWith("broken.json:", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void An_empty_scenario_file_is_refused()
    {
        var dir = Directory.CreateTempSubdirectory("scenarios");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "empty.json"), "null");

            var ex = Assert.Throws<InvalidOperationException>(() => ScenarioCatalog.LoadDirectory(dir.FullName));

            Assert.Equal("File is empty.", ex.Message);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void An_invalid_catalog_stops_construction_with_every_problem_listed()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ScenarioCatalog([Scenario("empty")], ScenarioActions.KnownKinds, Conditions));

        Assert.Contains("empty: has no steps.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("\"tour\": true", ex.Message, StringComparison.Ordinal);
    }

    // ---- matching ----

    [Fact]
    public void An_empty_needle_is_in_every_haystack()
    {
        Assert.True(Matching.ContainsToken("anything", ""));
        Assert.True(Matching.ContainsToken("", ""));
    }

    // ---- actions ----

    private sealed class Rig
    {
        public Rig()
        {
            Time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 8, 15, 0, 0, TimeSpan.Zero));
            World = new FakeWorld(Time, new ConsoleOptions());
            var options = new ConsoleOptions { Fakes = true };
            var status = new StatusService(World, World, World, World, World, World, World, new Orders.Console.Events.EventStore(), new Orders.Console.Events.SourceHealth(), options, Time);
            Actions = new ScenarioActions(World, World, World, new ScoreboardService(World, World, World, options, Time), status);
        }

        public FakeTimeProvider Time { get; }

        public FakeWorld World { get; }

        public ScenarioActions Actions { get; }
    }

    [Fact]
    public void The_real_actions_declare_every_known_kind()
    {
        Assert.Same(ScenarioActions.KnownKinds, new Rig().Actions.Kinds);
    }

    [Fact]
    public async Task An_unknown_action_kind_throws()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new Rig().Actions.ExecuteAsync("nope", new Dictionary<string, string>(), Ct));

        Assert.Equal("Unknown action kind 'nope'.", ex.Message);
    }

    [Theory]
    [InlineData("open", "No open issues labeled nothing.")]
    [InlineData("all", "No issues labeled nothing yet.")]
    public async Task Listing_issues_says_so_when_there_are_none(string state, string expected)
    {
        var rig = new Rig();

        var outcome = await rig.Actions.ExecuteAsync("github.listIssues", new Dictionary<string, string> { ["label"] = "nothing", ["state"] = state }, Ct);

        Assert.Equal([expected], outcome.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task An_unknown_condition_throws()
    {
        var rig = new Rig();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ConditionEvaluator(rig.World, rig.World).EvaluateAsync("nope", null, Ct));

        Assert.Equal("Unknown condition 'nope'.", ex.Message);
    }
}
