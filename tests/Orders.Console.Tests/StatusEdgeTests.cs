using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Events;
using Orders.Console.Integrations;
using Orders.Console.Integrations.Fakes;
using Orders.Console.Status;

namespace Orders.Console.Tests;

/// <summary>The scoreboard and Status panels when a dependency is missing, slow to change or broken.</summary>
public sealed class StatusEdgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 9, 15, 0, 0, TimeSpan.Zero));

    private ScoreboardService Scoreboard(IDemoRuns runs, ICostService? cost = null)
    {
        var world = new FakeWorld(_time, new ConsoleOptions());
        return new ScoreboardService(world, cost ?? world, runs, new ConsoleOptions(), _time);
    }

    // ---- scoreboard ----

    [Fact]
    public async Task An_unknown_demo_run_still_shows_the_numbers_but_does_not_save()
    {
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).Returns((string?)null);

        var shown = await Scoreboard(runs).ShowAsync(Ct);

        Assert.Null(shown.Board.Run);
        Assert.Null(shown.Saved);
        Assert.Equal("the demo run number is unknown", shown.SaveError);
        Assert.Equal("unavailable", shown.Board.Row("run-cost")!.Value);
        Assert.Equal("Demo run unknown", shown.Board.Row("run-cost")!.Hint);
        await runs.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task A_failed_save_is_reported_but_the_numbers_still_show()
    {
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).Returns("8");
        runs.SaveAsync("8", Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("bucket is gone"));

        var shown = await Scoreboard(runs).ShowAsync(Ct);

        Assert.Equal("8", shown.Board.Run);
        Assert.Null(shown.Saved);
        Assert.Equal("bucket is gone", shown.SaveError);
        Assert.NotEmpty(shown.Board.Rows);
    }

    [Fact]
    public async Task Cost_and_run_number_are_optional_on_the_scoreboard()
    {
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("ssm down"));
        var cost = Substitute.For<ICostService>();
        cost.GetCostAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("ce down"));

        var board = await Scoreboard(runs, cost).GetAsync(Ct);

        Assert.Null(board.Run);
        Assert.Equal("unavailable", board.Row("cost")!.Value);
        Assert.Equal("", board.Row("cost")!.Hint);
        Assert.Equal("unavailable", board.Row("run-cost")!.Value);
    }

    [Fact]
    public async Task A_run_cost_that_cannot_be_read_shows_as_unavailable()
    {
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).Returns("8");
        var cost = Substitute.For<ICostService>();
        cost.GetCostAsync(Arg.Any<CancellationToken>()).Returns(new CostSummary(10m, 1m, "USD", _time.GetUtcNow()));
        cost.GetRunCostAsync("8", Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("ce down"));

        var board = await Scoreboard(runs, cost).GetAsync(Ct);

        Assert.Equal("unavailable", board.Row("run-cost")!.Value);
        Assert.Equal("$10.00", board.Row("cost")!.Value);
    }

    [Fact]
    public async Task Past_runs_skip_files_that_are_not_snapshots_and_name_runs_that_lack_a_number()
    {
        var runs = Substitute.For<IDemoRuns>();
        var board = new Orders.Console.Status.Scoreboard([new ScoreRow("ci-p90", "CI", "1 min", "")], _time.GetUtcNow());
        runs.ListAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new RunSnapshotFile("3", _time.GetUtcNow(), "this is not json"),
            new RunSnapshotFile("4", _time.GetUtcNow(), System.Text.Json.JsonSerializer.Serialize(board, ScoreboardService.Json)),
            new RunSnapshotFile("5", _time.GetUtcNow(), "null"),
        ]);
        var service = Scoreboard(runs);

        var past = await service.PastRunsAsync(Ct);

        Assert.Equal(["4"], past.Select(b => b.Run));
        Assert.Same(past, service.LatestPastRuns);
    }

    [Theory]
    [InlineData(null, "no data")]
    [InlineData(42, "42 s")]
    [InlineData(125, "2 min 5 s")]
    [InlineData(3725, "1 h 2 min")]
    [InlineData(93_700, "1 d 2 h")]
    public void Durations_read_in_the_largest_unit_that_fits(int? seconds, string expected) =>
        Assert.Equal(expected, ScoreboardService.Format(seconds is null ? null : TimeSpan.FromSeconds(seconds.Value)));

    // ---- status panels ----

    private static StatusService Status(IMonitoringService monitoring, IEnvironmentProbe probe, ConsoleOptions options, TimeProvider time)
    {
        var world = new FakeWorld(time, new ConsoleOptions());
        return new StatusService(probe, monitoring, world, world, world, world, world, new EventStore(), new SourceHealth(), options, time);
    }

    [Fact]
    public async Task A_panel_that_throws_carries_the_message_and_the_rest_still_load()
    {
        var monitoring = Substitute.For<IMonitoringService>();
        monitoring.GetAlarmsAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("cloudwatch is down"));
        var world = new FakeWorld(_time, new ConsoleOptions());
        var status = Status(monitoring, world, new ConsoleOptions { Fakes = true }, _time);

        var snapshot = await status.GetAsync(Ct);

        Assert.False(snapshot.Alarms.Ok);
        Assert.Equal("cloudwatch is down", snapshot.Alarms.Error);
        Assert.Null(snapshot.Alarms.Value);
        Assert.True(snapshot.Prod.Ok);
    }

    [Fact]
    public async Task In_real_mode_panels_are_cached_and_a_failing_one_is_retried_after_a_short_wait()
    {
        var monitoring = Substitute.For<IMonitoringService>();
        monitoring.GetTrafficAsync(Arg.Any<CancellationToken>()).Returns(
            _ => throw new InvalidOperationException("alb is down"),
            _ => Task.FromResult<IReadOnlyList<EnvironmentTraffic>>([]));
        var world = new FakeWorld(_time, new ConsoleOptions());
        var status = Status(monitoring, world, new ConsoleOptions(), _time);

        var first = await status.GetTrafficAsync(Ct);
        var cached = await status.GetTrafficAsync(Ct);
        Assert.Equal("alb is down", first.Error);
        Assert.Same(first, cached);
        await monitoring.Received(1).GetTrafficAsync(Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromSeconds(31));
        var retried = await status.GetTrafficAsync(Ct);

        Assert.True(retried.Ok);
        await monitoring.Received(2).GetTrafficAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Invalidating_a_panel_forces_a_fresh_read()
    {
        var monitoring = Substitute.For<IMonitoringService>();
        monitoring.GetTrafficAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<EnvironmentTraffic>>([]));
        var status = Status(monitoring, new FakeWorld(_time, new ConsoleOptions()), new ConsoleOptions(), _time);

        await status.GetTrafficAsync(Ct);
        status.Invalidate(StatusService.TrafficPanel);
        await status.GetTrafficAsync(Ct);

        await monitoring.Received(2).GetTrafficAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_empty_panel_is_not_ok_even_without_an_error()
    {
        var monitoring = Substitute.For<IMonitoringService>();
        monitoring.GetTrafficAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<EnvironmentTraffic>>(null!));
        var status = Status(monitoring, new FakeWorld(_time, new ConsoleOptions()), new ConsoleOptions(), _time);

        var panel = await status.GetTrafficAsync(Ct);

        Assert.Null(panel.Error);
        Assert.False(panel.Ok);
    }
}
