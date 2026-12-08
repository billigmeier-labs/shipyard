using Amazon.CostExplorer;
using Amazon.CostExplorer.Model;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orders.Console.Integrations.Aws;

namespace Orders.Console.Tests;

public sealed class AwsCostTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 30, 0, TimeSpan.Zero);

    private readonly IAmazonCostExplorer _ce = Substitute.For<IAmazonCostExplorer>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private AwsCost Sut() => new(_ce, new ConsoleOptions(), _time);

    private static ResultByTime Day(string? start, string? amount, string? unit = "USD") => new()
    {
        TimePeriod = start is null ? null : new DateInterval { Start = start },
        Total = amount is null ? null : new Dictionary<string, MetricValue> { ["UnblendedCost"] = new() { Amount = amount, Unit = unit } },
    };

    [Fact]
    public async Task Month_to_date_sums_days_and_picks_out_today()
    {
        GetCostAndUsageRequest? seen = null;
        _ce.GetCostAndUsageAsync(Arg.Do<GetCostAndUsageRequest>(r => seen = r), Arg.Any<CancellationToken>()).Returns(new GetCostAndUsageResponse
        {
            ResultsByTime =
            [
                Day("2026-12-01", "1.004"),
                Day("2026-12-07", "2.5"),
                Day("2026-12-08", "0.336", "EUR"),
                Day("2026-12-09", null),
                Day(null, null),
                new ResultByTime { Total = new Dictionary<string, MetricValue> { ["BlendedCost"] = new() { Amount = "99" } } },
            ],
        });

        var cost = await Sut().GetCostAsync(_ct);

        Assert.Equal(3.84m, cost.MonthToDate);
        Assert.Equal(0.34m, cost.Today);
        Assert.Equal("EUR", cost.Currency);
        Assert.Equal(Now, cost.AsOf);
        Assert.NotNull(seen);
        Assert.Equal("2026-12-01", seen.TimePeriod.Start);
        Assert.Equal("2026-12-09", seen.TimePeriod.End);
        Assert.Equal(Granularity.DAILY, seen.Granularity);
        Assert.Equal("shipyard", seen.Filter.Tags.Values.Single());
    }

    [Fact]
    public async Task Month_to_date_defaults_when_nothing_is_reported()
    {
        _ce.GetCostAndUsageAsync(Arg.Any<GetCostAndUsageRequest>(), Arg.Any<CancellationToken>()).Returns(
            new GetCostAndUsageResponse { ResultsByTime = null },
            new GetCostAndUsageResponse { ResultsByTime = [new ResultByTime { Total = new Dictionary<string, MetricValue> { ["UnblendedCost"] = new() } }] });

        var empty = await Sut().GetCostAsync(_ct);
        Assert.Equal((0m, 0m, "USD"), (empty.MonthToDate, empty.Today, empty.Currency));

        // A metric with no amount counts as zero and a null unit keeps the default currency.
        _time.Advance(TimeSpan.FromHours(2));
        var zero = await Sut().GetCostAsync(_ct);
        Assert.Equal((0m, 0m, "USD"), (zero.MonthToDate, zero.Today, zero.Currency));
    }

    [Fact]
    public async Task Answers_are_cached_for_an_hour()
    {
        _ce.GetCostAndUsageAsync(Arg.Any<GetCostAndUsageRequest>(), Arg.Any<CancellationToken>()).Returns(new GetCostAndUsageResponse { ResultsByTime = [Day("2026-12-08", "1")] });
        var sut = Sut();

        await sut.GetCostAsync(_ct);
        _time.Advance(TimeSpan.FromMinutes(59));
        await sut.GetCostAsync(_ct);
        await _ce.Received(1).GetCostAndUsageAsync(Arg.Any<GetCostAndUsageRequest>(), Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromMinutes(2));
        await sut.GetCostAsync(_ct);
        await _ce.Received(2).GetCostAndUsageAsync(Arg.Any<GetCostAndUsageRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_cost_filters_by_project_and_run_since_last_month_and_caches_per_run()
    {
        GetCostAndUsageRequest? seen = null;
        _ce.GetCostAndUsageAsync(Arg.Do<GetCostAndUsageRequest>(r => seen ??= r), Arg.Any<CancellationToken>()).Returns(
            new GetCostAndUsageResponse { ResultsByTime = [Day("2026-11-01", "1.111"), Day("2026-12-01", "2.224"), Day("2026-12-02", null)] },
            new GetCostAndUsageResponse { ResultsByTime = null });
        var sut = Sut();

        Assert.Equal(3.34m, await sut.GetRunCostAsync("7", _ct));
        Assert.Equal(3.34m, await sut.GetRunCostAsync("7", _ct));
        Assert.Equal(0m, await sut.GetRunCostAsync("8", _ct));

        Assert.NotNull(seen);
        Assert.Equal("2026-11-01", seen.TimePeriod.Start);
        Assert.Equal("2026-12-09", seen.TimePeriod.End);
        Assert.Equal(Granularity.MONTHLY, seen.Granularity);
        Assert.Equal(2, seen.Filter.And.Count);
        Assert.Equal(("demo-run", "7"), (seen.Filter.And[1].Tags.Key, seen.Filter.And[1].Tags.Values.Single()));
        await _ce.Received(2).GetCostAndUsageAsync(Arg.Any<GetCostAndUsageRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancelled_calls_do_not_reach_cost_explorer()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sut().GetCostAsync(cts.Token));
        await _ce.DidNotReceive().GetCostAndUsageAsync(Arg.Any<GetCostAndUsageRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Sdk_errors_propagate_and_are_not_cached()
    {
        _ce.GetCostAndUsageAsync(Arg.Any<GetCostAndUsageRequest>(), Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException<GetCostAndUsageResponse>(new AmazonCostExplorerException("denied")),
            _ => Task.FromResult(new GetCostAndUsageResponse { ResultsByTime = [Day("2026-12-08", "4")] }));
        var sut = Sut();

        await Assert.ThrowsAsync<AmazonCostExplorerException>(() => sut.GetRunCostAsync("1", _ct));
        Assert.Equal(4m, await sut.GetRunCostAsync("1", _ct));
    }
}
