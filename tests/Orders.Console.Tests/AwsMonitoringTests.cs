using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Amazon.CloudWatchLogs;
using Amazon.CloudWatchLogs.Model;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Domain;
using Orders.Console.Integrations.Aws;

namespace Orders.Console.Tests;

public sealed class AwsMonitoringTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 30, 42, TimeSpan.Zero);

    private readonly IAmazonCloudWatch _cloudWatch = Substitute.For<IAmazonCloudWatch>();
    private readonly IAmazonCloudWatchLogs _logs = Substitute.For<IAmazonCloudWatchLogs>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly ConsoleOptions _options = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private AwsMonitoring Sut() => new(_cloudWatch, _logs, _options, _time);

    private static MetricAlarm Alarm(string name, string? ns = null, params (string Name, string Value)[] dims) => new()
    {
        AlarmName = name,
        Namespace = ns,
        Dimensions = dims.Select(d => new Dimension { Name = d.Name, Value = d.Value }).ToList(),
    };

    private static MetricAlarm[] ElbAlarms() =>
    [
        Alarm("orders-prod-5xx", "AWS/ApplicationELB", ("LoadBalancer", "app/prod-lb/1"), ("TargetGroup", "targetgroup/prod/2"), ("Other", "x")),
        Alarm("orders-staging-5xx", "AWS/ApplicationELB", ("LoadBalancer", "app/stg-lb/3"), ("TargetGroup", "targetgroup/stg/4")),
    ];

    [Fact]
    public void Name_and_interval_come_from_options()
    {
        Assert.Equal("cloudwatch", Sut().Name);
        Assert.Equal(_options.AwsPollInterval, Sut().Interval);
    }

    [Fact]
    public async Task Alarms_are_merged_across_pages_with_defaults_and_sorted_by_name()
    {
        _cloudWatch.DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>()).Returns(
            new DescribeAlarmsResponse
            {
                NextToken = "t2",
                MetricAlarms =
                [
                    new MetricAlarm { AlarmName = "orders-b", StateValue = StateValue.ALARM, StateReason = "too many", StateUpdatedTimestamp = Now.UtcDateTime },
                    new MetricAlarm { AlarmName = "orders-a b" },
                ],
                CompositeAlarms = [new CompositeAlarm { AlarmName = "orders-c", StateValue = StateValue.OK }],
            },
            new DescribeAlarmsResponse { MetricAlarms = null, CompositeAlarms = null });

        var alarms = await Sut().GetAlarmsAsync(_ct);

        Assert.Equal(["orders-a b", "orders-b", "orders-c"], alarms.Select(a => a.Name));
        Assert.Equal("INSUFFICIENT_DATA", alarms[0].State);
        Assert.Equal(DateTimeOffset.MinValue, alarms[0].UpdatedAt);
        Assert.Contains("orders-a%20b", alarms[0].Url);
        Assert.Contains("us-east-1.console.aws.amazon.com", alarms[0].Url);
        Assert.Equal("ALARM", alarms[1].State);
        Assert.Equal("too many", alarms[1].Reason);
        Assert.Equal(Now.UtcDateTime, alarms[1].UpdatedAt.UtcDateTime);
        Assert.Equal("OK", alarms[2].State);
        await _cloudWatch.Received(1).DescribeAlarmsAsync(Arg.Is<DescribeAlarmsRequest>(r => r.NextToken == "t2" && r.AlarmNamePrefix == "orders-"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Alarms_with_no_results_are_empty()
    {
        _cloudWatch.DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeAlarmsResponse());
        Assert.Empty(await Sut().GetAlarmsAsync(_ct));
    }

    [Fact]
    public async Task Alarm_sdk_errors_propagate()
    {
        _cloudWatch.DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonCloudWatchException("denied"));
        await Assert.ThrowsAsync<AmazonCloudWatchException>(() => Sut().GetAlarmsAsync(_ct));
    }

    [Fact]
    public async Task Traffic_is_empty_without_load_balancer_alarms_and_skips_metric_queries()
    {
        _cloudWatch.DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeAlarmsResponse
        {
            MetricAlarms =
            [
                Alarm("orders-prod-cpu", "AWS/ECS", ("LoadBalancer", "x"), ("TargetGroup", "y")),
                Alarm("orders-prod-nodims", "AWS/ApplicationELB"),
                new MetricAlarm { AlarmName = "orders-prod-nulldims", Namespace = "AWS/ApplicationELB", Dimensions = null },
                Alarm("orders-prod-nogroup", "AWS/ApplicationELB", ("LoadBalancer", "x")),
                Alarm("orders-prod-nolb", "AWS/ApplicationELB", ("TargetGroup", "x")),
                Alarm("orders-other", "AWS/ApplicationELB", ("LoadBalancer", "x"), ("TargetGroup", "y")),
            ],
        });

        Assert.Empty(await Sut().GetTrafficAsync(_ct));
        await _cloudWatch.DidNotReceive().GetMetricDataAsync(Arg.Any<GetMetricDataRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Traffic_merges_pages_per_environment_and_keeps_only_balancer_dimensions()
    {
        var alarms = ElbAlarms().Append(Alarm("orders-prod-again", "AWS/ApplicationELB", ("LoadBalancer", "other"), ("TargetGroup", "other"))).ToList();
        _cloudWatch.DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>()).Returns(
            new DescribeAlarmsResponse { MetricAlarms = alarms.Take(1).ToList(), NextToken = "n" },
            new DescribeAlarmsResponse { MetricAlarms = alarms.Skip(1).ToList() });

        var m1 = new DateTime(2026, 12, 8, 10, 28, 0, DateTimeKind.Utc);
        var m2 = m1.AddMinutes(1);
        GetMetricDataRequest? seen = null;
        _cloudWatch.GetMetricDataAsync(Arg.Do<GetMetricDataRequest>(r => seen ??= r), Arg.Any<CancellationToken>()).Returns(
            new GetMetricDataResponse
            {
                NextToken = "m2",
                MetricDataResults =
                [
                    new MetricDataResult { Id = "r_prod", Timestamps = [m1], Values = [60] },
                    new MetricDataResult { Id = "e_prod", Timestamps = [m1], Values = [6] },
                    new MetricDataResult { Id = "p_prod", Timestamps = [m1], Values = [0.25] },
                ],
            },
            new GetMetricDataResponse
            {
                MetricDataResults =
                [
                    new MetricDataResult { Id = "r_prod", Timestamps = [m2], Values = [30] },
                    new MetricDataResult { Id = "p_prod", Timestamps = [m2], Values = [0.5] },
                    new MetricDataResult { Id = "r_staging", Timestamps = null, Values = null },
                ],
            });

        var traffic = await Sut().GetTrafficAsync(_ct);

        Assert.Equal(["prod", "staging"], traffic.Select(t => t.Environment));
        var prod = traffic[0];
        Assert.Equal(2, prod.Minutes.Count);
        Assert.Equal(90 / (double)AwsMonitoring.TrafficMinutes, prod.RequestsPerMinute);
        Assert.Equal(6d / 90, prod.ErrorRate);
        Assert.Equal(TimeSpan.FromSeconds(0.5), prod.P95Latency);
        Assert.Equal(30, prod.LatestRequests);
        Assert.Empty(traffic[1].Minutes);
        Assert.Equal(0, traffic[1].ErrorRate);
        Assert.Null(traffic[1].P95Latency);

        Assert.NotNull(seen);
        Assert.Equal(6, seen.MetricDataQueries.Count);
        var prodQuery = seen.MetricDataQueries.Single(q => q.Id == "r_prod");
        Assert.Equal(["LoadBalancer", "TargetGroup"], prodQuery.MetricStat.Metric.Dimensions.Select(d => d.Name));
        Assert.Equal("app/prod-lb/1", prodQuery.MetricStat.Metric.Dimensions[0].Value);
        Assert.Equal("p95", seen.MetricDataQueries.Single(q => q.Id == "p_staging").MetricStat.Stat);
        Assert.Equal(new DateTime(2026, 12, 8, 10, 30, 0, DateTimeKind.Utc), seen.EndTime);
        Assert.Equal(seen.EndTime!.Value.AddMinutes(-AwsMonitoring.TrafficMinutes), seen.StartTime);
        await _cloudWatch.Received(1).GetMetricDataAsync(Arg.Is<GetMetricDataRequest>(r => r.NextToken == "m2"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Traffic_targets_are_cached_for_ten_minutes()
    {
        _cloudWatch.DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeAlarmsResponse { MetricAlarms = ElbAlarms().ToList() });
        _cloudWatch.GetMetricDataAsync(Arg.Any<GetMetricDataRequest>(), Arg.Any<CancellationToken>()).Returns(new GetMetricDataResponse { MetricDataResults = null });
        var sut = Sut();

        var first = await sut.GetTrafficAsync(_ct);
        await sut.GetTrafficAsync(_ct);
        Assert.All(first, t => Assert.Empty(t.Minutes));
        await _cloudWatch.Received(1).DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromMinutes(11));
        await sut.GetTrafficAsync(_ct);
        await _cloudWatch.Received(2).DescribeAlarmsAsync(Arg.Any<DescribeAlarmsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Recent_errors_are_newest_first_capped_at_twelve_and_tolerate_missing_fields()
    {
        var events = Enumerable.Range(0, 14).Select(i => new FilteredLogEvent
        {
            Timestamp = Now.AddSeconds(-i).ToUnixTimeMilliseconds(),
            Message = $"  boom {i}\n",
            LogStreamName = "s",
        }).ToList();
        _logs.FilterLogEventsAsync(Arg.Any<FilterLogEventsRequest>(), Arg.Any<CancellationToken>()).Returns(
            new FilterLogEventsResponse { Events = events.Take(8).ToList(), NextToken = "p2" },
            new FilterLogEventsResponse { Events = events.Skip(8).ToList() });

        var lines = await Sut().GetRecentErrorsAsync(_ct);

        Assert.Equal(12, lines.Count);
        Assert.Equal("boom 0", lines[0].Message);
        Assert.Equal("s", lines[0].Stream);
        Assert.Equal("boom 11", lines[^1].Message);
        Assert.Equal(lines.OrderByDescending(l => l.At), lines);
        await _logs.Received(1).FilterLogEventsAsync(
            Arg.Is<FilterLogEventsRequest>(r => r.LogGroupName == "/ecs/orders-api/prod" && r.NextToken == "p2" && r.StartTime == Now.AddMinutes(-30).ToUnixTimeMilliseconds()),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Recent_errors_default_missing_values_and_handle_empty_results()
    {
        _logs.FilterLogEventsAsync(Arg.Any<FilterLogEventsRequest>(), Arg.Any<CancellationToken>()).Returns(
            new FilterLogEventsResponse { Events = [new FilteredLogEvent()] },
            new FilterLogEventsResponse { Events = null });
        var sut = Sut();

        var line = Assert.Single(await sut.GetRecentErrorsAsync(_ct));
        Assert.Equal(DateTimeOffset.UnixEpoch, line.At);
        Assert.Equal("", line.Message);
        Assert.Null(line.Stream);
        Assert.Empty(await sut.GetRecentErrorsAsync(_ct));
    }

    [Fact]
    public async Task Recent_errors_read_at_most_five_pages()
    {
        _logs.FilterLogEventsAsync(Arg.Any<FilterLogEventsRequest>(), Arg.Any<CancellationToken>()).Returns(new FilterLogEventsResponse { NextToken = "more" });
        Assert.Empty(await Sut().GetRecentErrorsAsync(_ct));
        await _logs.Received(5).FilterLogEventsAsync(Arg.Any<FilterLogEventsRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Log_sdk_errors_propagate()
    {
        _logs.FilterLogEventsAsync(Arg.Any<FilterLogEventsRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonCloudWatchLogsException("denied"));
        await Assert.ThrowsAsync<AmazonCloudWatchLogsException>(() => Sut().GetRecentErrorsAsync(_ct));
    }

    private static string History(string state) =>
        "{\"version\":\"1.0\",\"oldState\":{\"stateValue\":\"OK\"},\"newState\":{\"stateValue\":\"" + state + "\"}}";

    [Fact]
    public async Task Poll_turns_alarm_and_ok_transitions_into_events_and_skips_the_rest()
    {
        var at = Now.UtcDateTime;
        _cloudWatch.DescribeAlarmHistoryAsync(Arg.Any<DescribeAlarmHistoryRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeAlarmHistoryResponse
        {
            AlarmHistoryItems =
            [
                new AlarmHistoryItem { AlarmName = "orders-a", HistoryData = History("ALARM"), HistorySummary = "to alarm", Timestamp = at },
                new AlarmHistoryItem { AlarmName = "orders-b", HistoryData = History("OK"), HistorySummary = "to ok", Timestamp = at },
                new AlarmHistoryItem { AlarmName = "orders-c", HistoryData = History("INSUFFICIENT_DATA"), Timestamp = at },
                new AlarmHistoryItem { AlarmName = "orders-d", HistoryData = null, Timestamp = at },
                new AlarmHistoryItem { AlarmName = "other-e", HistoryData = History("ALARM"), Timestamp = at },
                new AlarmHistoryItem { AlarmName = null, HistoryData = History("ALARM"), Timestamp = at },
            ],
        });

        var since = Now.AddHours(-1);
        var events = await Sut().PollAsync(since, _ct);

        Assert.Collection(events,
            e =>
            {
                Assert.Equal(EventKinds.AlarmAlarm, e.Kind);
                Assert.Equal("orders-a", e.Subject);
                Assert.Equal("to alarm", e.Detail);
                Assert.Equal(Now.UtcDateTime, e.At.UtcDateTime);
                Assert.Contains("orders-a", e.Url);
            },
            e =>
            {
                Assert.Equal(EventKinds.AlarmOk, e.Kind);
                Assert.Equal("orders-b", e.Subject);
            });
        await _cloudWatch.Received(1).DescribeAlarmHistoryAsync(
            Arg.Is<DescribeAlarmHistoryRequest>(r => r.StartDate == since.UtcDateTime && r.EndDate == Now.UtcDateTime.AddMinutes(1) && r.HistoryItemType == HistoryItemType.StateUpdate),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Poll_with_no_history_is_empty()
    {
        _cloudWatch.DescribeAlarmHistoryAsync(Arg.Any<DescribeAlarmHistoryRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeAlarmHistoryResponse { AlarmHistoryItems = null });
        Assert.Empty(await Sut().PollAsync(Now, _ct));
    }

    [Fact]
    public async Task Poll_sdk_errors_propagate()
    {
        _cloudWatch.DescribeAlarmHistoryAsync(Arg.Any<DescribeAlarmHistoryRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonCloudWatchException("throttled"));
        await Assert.ThrowsAsync<AmazonCloudWatchException>(() => Sut().PollAsync(Now, _ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"newState\":{}}")]
    public void NewState_is_null_for_missing_or_malformed_history(string? data) => Assert.Null(AwsMonitoring.NewState(data));

    [Fact]
    public void NewState_reads_the_new_state_value() => Assert.Equal("ALARM", AwsMonitoring.NewState(History("ALARM")));

    [Fact]
    public void Traffic_error_rate_is_zero_without_requests()
    {
        var t = AwsMonitoring.Traffic("prod", [], new() { [Now] = 3 }, []);
        Assert.Equal(0, t.ErrorRate);
        Assert.Null(t.P95Latency);
        Assert.Equal(3, Assert.Single(t.Minutes).Errors5xx);
    }
}
