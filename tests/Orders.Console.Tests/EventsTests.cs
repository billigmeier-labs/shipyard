using Microsoft.Extensions.Logging.Abstractions;
using Orders.Console.Domain;
using Orders.Console.Events;
using Orders.Console.Integrations;
using Orders.Console.Scenarios;

namespace Orders.Console.Tests;

public sealed class EventStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 8, 15, 0, 0, TimeSpan.Zero);

    private static ConsoleEvent At(int seconds, string kind = EventKinds.IssueOpened, string subject = "issue#1") =>
        new(T0.AddSeconds(seconds), kind, subject, "d");

    [Fact]
    public void The_same_event_is_only_recorded_once()
    {
        var store = new EventStore();

        Assert.Equal(1, store.Add([At(0), At(0)]));
        Assert.Equal(0, store.Add([At(0)]));
        store.Add(At(0));
        Assert.Single(store.Latest(10));
    }

    [Fact]
    public void Events_are_kept_in_time_order_and_read_newest_first()
    {
        var store = new EventStore();
        store.Add([At(30), At(10), At(20)]);

        Assert.Equal([30, 20, 10], store.Latest(10).Select(e => (int)(e.At - T0).TotalSeconds));
        Assert.Equal([30, 20], store.Latest(2).Select(e => (int)(e.At - T0).TotalSeconds));
        Assert.Equal([20, 30], store.Since(T0.AddSeconds(20)).Select(e => (int)(e.At - T0).TotalSeconds));
    }

    [Fact]
    public void Counting_looks_at_one_kind_since_a_time()
    {
        var store = new EventStore();
        store.Add([At(0, EventKinds.PrMerged, "pr#1"), At(60, EventKinds.PrMerged, "pr#2"), At(61, EventKinds.PrOpened, "pr#3")]);

        Assert.Equal(1, store.Count(EventKinds.PrMerged, T0.AddSeconds(30)));
        Assert.Equal(2, store.Count(EventKinds.PrMerged, T0));
        Assert.Equal(0, store.Count(EventKinds.AlarmOk, T0));
    }

    [Fact]
    public void The_store_forgets_the_oldest_events_past_its_capacity_and_may_see_them_again()
    {
        var store = new EventStore();
        store.Add(Enumerable.Range(0, 5002).Select(i => At(i)).ToList());

        var all = store.Since(DateTimeOffset.MinValue);
        Assert.Equal(5000, all.Count);
        Assert.Equal(T0.AddSeconds(2), all[0].At);
        Assert.Equal(T0.AddSeconds(5001), all[^1].At);

        // An evicted event's key is gone too, so it is accepted again (and evicted again, being the oldest).
        Assert.Equal(1, store.Add([At(0)]));
        Assert.Equal(5000, store.Since(DateTimeOffset.MinValue).Count);
    }
}

public sealed class SourceHealthTests
{
    [Fact]
    public void The_last_result_per_source_wins_and_sources_are_listed_by_name()
    {
        var health = new SourceHealth();
        var at = new DateTimeOffset(2026, 11, 8, 15, 0, 0, TimeSpan.Zero);

        health.Failed("github", at, "rate limited");
        health.Ok("aws", at);
        health.Failed("aws", at.AddSeconds(5), "throttled");
        health.Ok("github", at.AddSeconds(10));

        Assert.Equal(
            [new SourceState("aws", false, at.AddSeconds(5), "throttled"), new SourceState("github", true, at.AddSeconds(10), null)],
            health.All());
    }
}

public sealed class EventCollectorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Source(string name, Func<int, IReadOnlyList<ConsoleEvent>> poll, int signalAfter, TaskCompletionSource done) : IEventSource
    {
        private int _polls;

        public string Name => name;

        public TimeSpan Interval => TimeSpan.Zero;

        public DateTimeOffset? LastSince { get; private set; }

        public Task<IReadOnlyList<ConsoleEvent>> PollAsync(DateTimeOffset since, CancellationToken ct)
        {
            LastSince = since;
            var n = Interlocked.Increment(ref _polls);
            try
            {
                return Task.FromResult(poll(n));
            }
            finally
            {
                if (n >= signalAfter)
                {
                    done.TrySetResult();
                }
            }
        }
    }

    private sealed class ThrowingConditions(TaskCompletionSource done) : IConditionEvaluator
    {
        private int _calls;

        public IReadOnlySet<string> Names { get; } = new HashSet<string> { "boom" };

        public Task<bool> EvaluateAsync(string name, string? subject, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) >= 2)
            {
                done.TrySetResult();
            }

            throw new InvalidOperationException("condition exploded");
        }
    }

    [Fact]
    public async Task It_records_what_sources_report_and_keeps_going_when_a_source_or_the_engine_fails()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConsoleEvent(DateTimeOffset.UtcNow, EventKinds.IssueOpened, "issue#7", "someone: hello");
        var good = new Source("good", _ => [seen], 2, polled);
        var bad = new Source("bad", _ => throw new InvalidOperationException("source exploded"), 2, failed);

        var options = new ConsoleOptions { EngineTick = TimeSpan.FromMilliseconds(5) };
        var store = new EventStore();
        var conditions = new ThrowingConditions(ticked);
        var catalog = new ScenarioCatalog(
        [
            new ScenarioDefinition
            {
                Id = "s",
                Title = "s",
                Tour = true,
                Steps = [new StepDefinition { Id = "only", Title = "only", Wait = [new WaitCondition { Condition = "boom", Description = "boom" }] }],
            },
        ],
        new HashSet<string>(),
        conditions.Names);
        using var engine = new ScenarioEngine(catalog, store, new RecordingActions(), conditions, options, TimeProvider.System, NullLogger<ScenarioEngine>.Instance);
        var health = new SourceHealth();
        var collector = new EventCollector([good, bad], store, engine, health, options, TimeProvider.System, NullLogger<EventCollector>.Instance);

        // StartAsync begins the loop; the first tick fails only once a run is waiting on the throwing condition.
        await collector.StartAsync(Ct);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            await engine.StartAsync("s", cts.Token).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            await Task.WhenAll(polled.Task, failed.Task, ticked.Task).WaitAsync(cts.Token);
        }
        finally
        {
            await collector.StopAsync(CancellationToken.None);
        }

        Assert.Equal(seen, Assert.Single(store.Latest(10)));
        var states = health.All();
        Assert.True(states.Single(s => s.Name == "good").Ok);
        Assert.False(states.Single(s => s.Name == "bad").Ok);
        Assert.Equal("source exploded", states.Single(s => s.Name == "bad").Error);
        // The cursor moves up to the last poll (minus an overlap) after the first successful one.
        Assert.True(good.LastSince > DateTimeOffset.UtcNow.AddHours(-1));
    }
}
