using Microsoft.Extensions.Time.Testing;
using Orders.Console.Domain;
using Orders.Console.Integrations;
using Orders.Console.Integrations.Fakes;

namespace Orders.Console.Tests;

/// <summary>The fake world's less-travelled branches: heavier load shapes, work that is cancelled before its turn, and suppressed alarms.</summary>
public sealed class FakeWorldEdgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 8, 15, 0, 0, TimeSpan.Zero));
    private readonly FakeWorld _world;
    private readonly DateTimeOffset _start;

    public FakeWorldEdgeTests()
    {
        _world = new FakeWorld(_time, new ConsoleOptions { FakeStep = TimeSpan.FromSeconds(3) });
        _start = _time.GetUtcNow();
    }

    private List<ConsoleEvent> NewEvents() => _world.Events.Where(e => e.At >= _start).ToList();

    /// <summary>Whole simulation steps (three seconds each); every call lets the world catch up.</summary>
    private async Task AdvanceAsync(int steps)
    {
        for (var i = 0; i < steps * 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await _world.GetAlarmsAsync(Ct);
        }
    }

    [Theory]
    [InlineData("normal", 300)]
    [InlineData("peak", 1500)]
    [InlineData("spike", 600)]
    public async Task Production_traffic_follows_the_load_scenario(string scenario, double perMinute)
    {
        await _world.StartAsync(scenario, 30, Ct);
        _time.Advance(TimeSpan.FromMinutes(5));

        var prod = (await _world.GetTrafficAsync(Ct)).Single(t => t.Environment == "prod");

        // The last minute that started after the load did carries the scenario's rate (plus a few requests of jitter).
        Assert.InRange(prod.Minutes[^2].Requests, perMinute - 2, perMinute + 2);
    }

    [Fact]
    public async Task An_issue_closed_before_triage_is_left_alone()
    {
        var issue = await _world.CreateIssueAsync(new NewIssue("Something small", "", []), Ct);
        await _world.CloseIssueAsync(issue.Number, Ct);

        await AdvanceAsync(5);

        Assert.DoesNotContain(NewEvents(), e => e.Kind is EventKinds.IssueLabeled or EventKinds.IssueAssigned or EventKinds.PrOpened);
    }

    [Fact]
    public async Task A_pull_request_closed_before_its_checks_never_gets_them()
    {
        var pr = await _world.OpenPullRequestAsync(new NewPullRequest("agent/1-x", "main", "feat: x", ""), Ct);
        await _world.ClosePullRequestAsync(pr.Number, Ct);

        await AdvanceAsync(5);

        Assert.DoesNotContain(NewEvents(), e => e.Kind is EventKinds.CheckCompleted or EventKinds.PreviewUp);
        Assert.Single(NewEvents(), e => e.Kind == EventKinds.PreviewDown);
    }

    [Fact]
    public async Task A_pull_request_closed_after_its_checks_is_not_merged()
    {
        var pr = await _world.OpenPullRequestAsync(new NewPullRequest("agent/2-y", "main", "feat: y", ""), Ct);
        await AdvanceAsync(1);
        Assert.Contains(NewEvents(), e => e.Kind == EventKinds.CheckCompleted);

        await _world.ClosePullRequestAsync(pr.Number, Ct);
        await AdvanceAsync(6);

        Assert.DoesNotContain(NewEvents(), e => e.Kind is EventKinds.PrMerged or EventKinds.DeployStarted);
    }

    [Fact]
    public async Task Closing_a_pull_request_twice_announces_the_preview_going_down_once()
    {
        var pr = await _world.OpenPullRequestAsync(new NewPullRequest("agent/3-z", "main", "feat: z", ""), Ct);

        await _world.ClosePullRequestAsync(pr.Number, Ct);
        await _world.ClosePullRequestAsync(pr.Number, Ct);

        Assert.Single(NewEvents(), e => e.Kind == EventKinds.PreviewDown);
    }

    [Fact]
    public async Task A_bad_deploy_does_not_clear_an_alarm_the_fault_flag_is_still_causing()
    {
        await _world.SetFlagAsync(FakeWorld.FaultFlag, true, Ct);
        await AdvanceAsync(2);
        Assert.Contains(await _world.GetAlarmsAsync(Ct), a => a.State == "ALARM");

        // The rollback of the canned bug would normally clear every alarm; this one has another cause.
        await _world.OpenPullRequestAsync(new NewPullRequest(FakeWorld.CannedBugBranch, "main", "perf: cache prices", ""), Ct);
        // Seven steps: the rollback and its clean-up have run, the agent's own fix for the flag has not deployed yet.
        await AdvanceAsync(7);

        Assert.Contains(NewEvents(), e => e.Kind == EventKinds.DeployRolledBack);
        Assert.Contains(await _world.GetAlarmsAsync(Ct), a => a is { Name: FakeWorld.ErrorAlarm, State: "ALARM" });
    }

    [Fact]
    public async Task A_bad_deploy_does_not_raise_the_error_alarm_again_once_the_fault_is_fixed()
    {
        await _world.SetFlagAsync(FakeWorld.FaultFlag, true, Ct);
        await AdvanceAsync(14);
        Assert.Contains(NewEvents(), e => e.Kind == EventKinds.AlarmOk);
        var alarms = NewEvents().Count(e => e.Kind == EventKinds.AlarmAlarm);

        await _world.OpenPullRequestAsync(new NewPullRequest(FakeWorld.CannedBugBranch, "main", "perf: cache prices", ""), Ct);
        await AdvanceAsync(10);

        Assert.Contains(NewEvents(), e => e.Kind == EventKinds.DeployRolledBack);
        Assert.Equal(alarms, NewEvents().Count(e => e.Kind == EventKinds.AlarmAlarm));
    }
}
