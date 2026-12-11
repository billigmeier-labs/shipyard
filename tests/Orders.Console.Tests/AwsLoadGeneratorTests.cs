using Amazon.ECS;
using Amazon.ECS.Model;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Integrations;
using Orders.Console.Integrations.Aws;
using EcsKeyValue = Amazon.ECS.Model.KeyValuePair;
using EcsTask = Amazon.ECS.Model.Task;
using Task = System.Threading.Tasks.Task;

namespace Orders.Console.Tests;

public sealed class AwsLoadGeneratorTests
{
    private static readonly ConsoleOptions Options = new()
    {
        EcsCluster = "c1",
        LoadgenTaskDefinition = "shipyard-loadgen",
        LoadgenContainer = "loadgen",
        LoadgenSubnets = ["subnet-a", "subnet-b"],
        LoadgenSecurityGroups = ["sg-1"],
        LoadgenAssignPublicIp = true,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAmazonECS _ecs = Substitute.For<IAmazonECS>();

    private void Running(params EcsTask[] tasks)
    {
        _ecs.ListTasksAsync(Arg.Any<ListTasksRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListTasksResponse { TaskArns = tasks.Select(t => t.TaskArn).ToList() });
        _ecs.DescribeTasksAsync(Arg.Any<DescribeTasksRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeTasksResponse { Tasks = tasks.ToList() });
    }

    private void NothingRunning() =>
        _ecs.ListTasksAsync(Arg.Any<ListTasksRequest>(), Arg.Any<CancellationToken>()).Returns(new ListTasksResponse());

    private static EcsTask Task(string arn, DateTime created, DateTime? started, string? scenario, string? minutes)
    {
        var env = new List<EcsKeyValue>();
        if (scenario is not null)
        {
            env.Add(new EcsKeyValue { Name = "SCENARIO", Value = scenario });
        }

        if (minutes is not null)
        {
            env.Add(new EcsKeyValue { Name = "DURATION_MINUTES", Value = minutes });
        }

        return new EcsTask
        {
            TaskArn = arn,
            CreatedAt = created,
            StartedAt = started,
            Overrides = new TaskOverride { ContainerOverrides = [new ContainerOverride { Environment = env }] },
        };
    }

    [Fact]
    public async Task Status_is_idle_when_no_tasks_are_listed()
    {
        NothingRunning();

        var status = await new AwsLoadGenerator(_ecs, Options).GetStatusAsync(Ct);

        Assert.False(status.Running);
        Assert.Null(status.Scenario);
        await _ecs.DidNotReceiveWithAnyArgs().DescribeTasksAsync(default!, Ct);
        await _ecs.Received(1).ListTasksAsync(
            Arg.Is<ListTasksRequest>(r => r.Cluster == "c1" && r.StartedBy == "orders-console" && r.DesiredStatus == DesiredStatus.RUNNING),
            Ct);
    }

    [Fact]
    public async Task Status_is_idle_when_describe_returns_no_tasks()
    {
        _ecs.ListTasksAsync(Arg.Any<ListTasksRequest>(), Arg.Any<CancellationToken>()).Returns(new ListTasksResponse { TaskArns = ["arn:t/1"] });
        _ecs.DescribeTasksAsync(Arg.Any<DescribeTasksRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeTasksResponse());

        Assert.False((await new AwsLoadGenerator(_ecs, Options).GetStatusAsync(Ct)).Running);
    }

    [Fact]
    public async Task Status_reports_the_newest_task_with_scenario_and_end_time()
    {
        var old = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var started = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Running(
            Task("arn:aws:ecs:us-east-1:1:task/c1/old", old, old, "peak", "5"),
            Task("arn:aws:ecs:us-east-1:1:task/c1/new", started.AddMinutes(-1), started, "spike", "10"));

        var status = await new AwsLoadGenerator(_ecs, Options).GetStatusAsync(Ct);

        Assert.True(status.Running);
        Assert.Equal("spike", status.Scenario);
        Assert.Equal(new DateTimeOffset(started), status.StartedAt);
        Assert.Equal(new DateTimeOffset(started.AddMinutes(10)), status.EndsAt);
        Assert.Equal("new", status.TaskId);
        await _ecs.Received(1).DescribeTasksAsync(
            Arg.Is<DescribeTasksRequest>(r => r.Cluster == "c1" && r.Tasks.Count == 2), Ct);
    }

    [Fact]
    public async Task Status_falls_back_to_created_at_and_has_no_end_without_a_valid_duration()
    {
        var created = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Running(Task("arn:t/abc", created, null, "normal", "soon"));

        var status = await new AwsLoadGenerator(_ecs, Options).GetStatusAsync(Ct);

        Assert.True(status.Running);
        Assert.Equal(new DateTimeOffset(created), status.StartedAt);
        Assert.Null(status.EndsAt);
        Assert.Equal("abc", status.TaskId);
    }

    [Fact]
    public async Task Status_copes_with_a_task_that_has_no_overrides_or_arn()
    {
        Running(new EcsTask { CreatedAt = null });

        var status = await new AwsLoadGenerator(_ecs, Options).GetStatusAsync(Ct);

        Assert.True(status.Running);
        Assert.Null(status.Scenario);
        Assert.Null(status.StartedAt);
        Assert.Null(status.EndsAt);
        Assert.Null(status.TaskId);
    }

    [Fact]
    public async Task Status_has_no_end_without_a_duration_override()
    {
        Running(Task("arn:t/x", DateTime.UtcNow, DateTime.UtcNow, "normal", null));

        var status = await new AwsLoadGenerator(_ecs, Options).GetStatusAsync(Ct);

        Assert.Equal("normal", status.Scenario);
        Assert.Null(status.EndsAt);
    }

    [Fact]
    public async Task Status_lets_ecs_errors_through()
    {
        _ecs.ListTasksAsync(Arg.Any<ListTasksRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonECSException("denied"));

        await Assert.ThrowsAsync<AmazonECSException>(() => new AwsLoadGenerator(_ecs, Options).GetStatusAsync(Ct));
    }

    [Fact]
    public async Task Start_needs_subnets()
    {
        var generator = new AwsLoadGenerator(_ecs, new ConsoleOptions());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => generator.StartAsync("normal", 5, Ct));

        Assert.Contains("LOADGEN_SUBNETS", ex.Message);
        await _ecs.DidNotReceiveWithAnyArgs().RunTaskAsync(default!, Ct);
    }

    [Fact]
    public async Task Start_stops_running_tasks_then_runs_one_with_tags_and_overrides()
    {
        Running(new EcsTask { TaskArn = "arn:t/old", CreatedAt = DateTime.UtcNow });
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).Returns("7");
        _ecs.RunTaskAsync(Arg.Any<RunTaskRequest>(), Arg.Any<CancellationToken>()).Returns(new RunTaskResponse());

        await new AwsLoadGenerator(_ecs, Options, runs).StartAsync("peak", 12, Ct);

        await _ecs.Received(1).StopTaskAsync(
            Arg.Is<StopTaskRequest>(r => r.Cluster == "c1" && r.Task == "arn:t/old" && r.Reason == "Stopped from the demo console"), Ct);
        await _ecs.Received(1).RunTaskAsync(Arg.Is<RunTaskRequest>(r =>
            r.Cluster == "c1"
            && r.TaskDefinition == "shipyard-loadgen"
            && r.LaunchType == LaunchType.FARGATE
            && r.Count == 1
            && r.StartedBy == "orders-console"
            && r.Tags.Count == 3
            && r.Tags.Any(t => t.Key == "project" && t.Value == "shipyard")
            && r.Tags.Any(t => t.Key == "component" && t.Value == "loadgen")
            && r.Tags.Any(t => t.Key == "demo-run" && t.Value == "7")
            && r.NetworkConfiguration.AwsvpcConfiguration.Subnets.SequenceEqual(Options.LoadgenSubnets)
            && r.NetworkConfiguration.AwsvpcConfiguration.SecurityGroups.SequenceEqual(Options.LoadgenSecurityGroups)
            && r.NetworkConfiguration.AwsvpcConfiguration.AssignPublicIp == AssignPublicIp.ENABLED
            && r.Overrides.ContainerOverrides.Single().Name == "loadgen"
            && r.Overrides.ContainerOverrides.Single().Environment.Any(e => e.Name == "SCENARIO" && e.Value == "peak")
            && r.Overrides.ContainerOverrides.Single().Environment.Any(e => e.Name == "DURATION_MINUTES" && e.Value == "12")), Ct);
    }

    [Fact]
    public async Task Start_without_a_run_store_leaves_out_the_run_tag_and_can_disable_public_ip()
    {
        NothingRunning();
        _ecs.RunTaskAsync(Arg.Any<RunTaskRequest>(), Arg.Any<CancellationToken>()).Returns(new RunTaskResponse());
        var options = new ConsoleOptions { LoadgenSubnets = ["s"], LoadgenAssignPublicIp = false };

        await new AwsLoadGenerator(_ecs, options).StartAsync("normal", 1, Ct);

        await _ecs.Received(1).RunTaskAsync(Arg.Is<RunTaskRequest>(r =>
            r.Tags.Count == 2
            && r.Tags.All(t => t.Key != "demo-run")
            && r.NetworkConfiguration.AwsvpcConfiguration.AssignPublicIp == AssignPublicIp.DISABLED), Ct);
        await _ecs.DidNotReceiveWithAnyArgs().StopTaskAsync(default!, Ct);
    }

    [Fact]
    public async Task Start_still_runs_when_the_run_number_cannot_be_read()
    {
        NothingRunning();
        _ecs.RunTaskAsync(Arg.Any<RunTaskRequest>(), Arg.Any<CancellationToken>()).Returns(new RunTaskResponse());
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("ssm down"));

        await new AwsLoadGenerator(_ecs, new ConsoleOptions { LoadgenSubnets = ["s"] }, runs).StartAsync("normal", 1, Ct);

        await _ecs.Received(1).RunTaskAsync(Arg.Is<RunTaskRequest>(r => r.Tags.All(t => t.Key != "demo-run")), Ct);
    }

    [Fact]
    public async Task Start_does_not_swallow_cancellation_while_reading_the_run_number()
    {
        NothingRunning();
        var runs = Substitute.For<IDemoRuns>();
        runs.GetCurrentRunAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AwsLoadGenerator(_ecs, new ConsoleOptions { LoadgenSubnets = ["s"] }, runs).StartAsync("normal", 1, Ct));
        await _ecs.DidNotReceiveWithAnyArgs().RunTaskAsync(default!, Ct);
    }

    [Fact]
    public async Task Start_reports_run_task_failures()
    {
        NothingRunning();
        _ecs.RunTaskAsync(Arg.Any<RunTaskRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RunTaskResponse { Failures = [new Failure { Reason = "RESOURCE:CPU", Detail = "no capacity" }] });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AwsLoadGenerator(_ecs, new ConsoleOptions { LoadgenSubnets = ["s"] }).StartAsync("normal", 1, Ct));

        Assert.Equal("RunTask failed: RESOURCE:CPU no capacity", ex.Message);
    }

    [Fact]
    public async Task Start_lets_run_task_errors_through()
    {
        NothingRunning();
        _ecs.RunTaskAsync(Arg.Any<RunTaskRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonECSException("denied"));

        await Assert.ThrowsAsync<AmazonECSException>(
            () => new AwsLoadGenerator(_ecs, new ConsoleOptions { LoadgenSubnets = ["s"] }).StartAsync("normal", 1, Ct));
    }

    [Fact]
    public async Task Stop_stops_every_running_task()
    {
        Running(new EcsTask { TaskArn = "arn:t/1" }, new EcsTask { TaskArn = "arn:t/2" });

        await new AwsLoadGenerator(_ecs, Options).StopAsync(Ct);

        await _ecs.Received(1).StopTaskAsync(Arg.Is<StopTaskRequest>(r => r.Task == "arn:t/1"), Ct);
        await _ecs.Received(1).StopTaskAsync(Arg.Is<StopTaskRequest>(r => r.Task == "arn:t/2"), Ct);
    }
}
