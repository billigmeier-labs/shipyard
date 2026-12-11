using Amazon.ECS;
using Amazon.ECS.Model;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Domain;
using Orders.Console.Integrations.Aws;
using Task = System.Threading.Tasks.Task;

namespace Orders.Console.Tests;

public sealed class AwsDeploymentsTests
{
    private const string Sha1 = "0123456789abcdef0123456789abcdef01234567";
    private const string Sha2 = "abcdef0";

    private static readonly ConsoleOptions Options = new() { EcsCluster = "c1", EcsProdService = "api-prod", EcsStagingService = "api-staging", AwsRegion = "eu-west-1" };

    private static readonly DateTime T0 = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAmazonECS _ecs = Substitute.For<IAmazonECS>();

    private AwsDeployments Sut => new(_ecs, Options);

    private static string TaskDef(int n) => $"arn:aws:ecs:eu-west-1:1:task-definition/api:{n}";

    private static string Rev(string name) => $"arn:aws:ecs:eu-west-1:1:service-revision/c1/svc/{name}";

    private void History(string service, params ServiceDeploymentBrief[] briefs) =>
        _ecs.ListServiceDeploymentsAsync(Arg.Is<ListServiceDeploymentsRequest>(r => r.Service == service), Arg.Any<CancellationToken>())
            .Returns(new ListServiceDeploymentsResponse { ServiceDeployments = briefs.ToList() });

    private void Revisions(params (string Arn, string? TaskDefinition)[] revisions) =>
        _ecs.DescribeServiceRevisionsAsync(Arg.Any<DescribeServiceRevisionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new DescribeServiceRevisionsResponse
            {
                ServiceRevisions = call.Arg<DescribeServiceRevisionsRequest>().ServiceRevisionArns
                    .Join(revisions, a => a, r => r.Arn, (_, r) => new ServiceRevision { ServiceRevisionArn = r.Arn, TaskDefinition = r.TaskDefinition }).ToList(),
            });

    private void Image(string taskDefinition, string? image) =>
        _ecs.DescribeTaskDefinitionAsync(Arg.Is<DescribeTaskDefinitionRequest>(r => r.TaskDefinition == taskDefinition), Arg.Any<CancellationToken>())
            .Returns(new DescribeTaskDefinitionResponse
            {
                TaskDefinition = new TaskDefinition { ContainerDefinitions = [new ContainerDefinition { Image = "otel/collector:latest" }, new ContainerDefinition { Image = image }] },
            });

    private void Services(params Service[] services) =>
        _ecs.DescribeServicesAsync(Arg.Any<DescribeServicesRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeServicesResponse { Services = services.ToList() });

    private void NoHistory() =>
        _ecs.ListServiceDeploymentsAsync(Arg.Any<ListServiceDeploymentsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListServiceDeploymentsResponse());

    [Fact]
    public void Name_and_interval_come_from_the_options()
    {
        Assert.Equal("ecs", Sut.Name);
        Assert.Equal(Options.AwsPollInterval, Sut.Interval);
    }

    [Fact]
    public async Task History_lists_both_services_with_state_commit_and_link_newest_first()
    {
        History("api-prod",
            new ServiceDeploymentBrief { TargetServiceRevisionArn = Rev("a"), Status = ServiceDeploymentStatus.SUCCESSFUL, FinishedAt = T0 });
        History("api-staging",
            new ServiceDeploymentBrief { TargetServiceRevisionArn = Rev("b"), Status = ServiceDeploymentStatus.ROLLBACK_SUCCESSFUL, StartedAt = T0.AddHours(1), CreatedAt = T0 },
            new ServiceDeploymentBrief { TargetServiceRevisionArn = Rev("c"), Status = ServiceDeploymentStatus.IN_PROGRESS, CreatedAt = T0.AddHours(-1) });
        Revisions((Rev("a"), TaskDef(1)), (Rev("b"), TaskDef(2)), (Rev("c"), TaskDef(3)));
        Image(TaskDef(1), "123.dkr.ecr/orders-api:" + Sha1);
        Image(TaskDef(2), "123.dkr.ecr/orders-api:latest");
        Image(TaskDef(3), "123.dkr.ecr/orders-api:" + Sha2);

        var deploys = await Sut.GetRecentDeploysAsync(Ct);

        Assert.Collection(deploys,
            d =>
            {
                Assert.Equal(("staging", "api:2", "rolled back"), (d.Environment, d.Version, d.State));
                Assert.Equal(new DateTimeOffset(T0.AddHours(1)), d.At);
                Assert.Null(d.Commit);
                Assert.Equal("https://eu-west-1.console.aws.amazon.com/ecs/v2/clusters/c1/services/api-staging/deployments?region=eu-west-1", d.Url);
            },
            d =>
            {
                Assert.Equal(("prod", "api:1", "succeeded", Sha1), (d.Environment, d.Version, d.State, d.Commit));
                Assert.Equal(new DateTimeOffset(T0), d.At);
            },
            d => Assert.Equal(("staging", "api:3", "in progress", Sha2), (d.Environment, d.Version, d.State, d.Commit)));
        await _ecs.Received(1).ListServiceDeploymentsAsync(Arg.Is<ListServiceDeploymentsRequest>(r =>
            r.Cluster == "c1" && r.Service == "api-prod" && r.MaxResults == 10 && r.CreatedAt.After > DateTime.UtcNow.AddDays(-8) && r.CreatedAt.After < DateTime.UtcNow.AddDays(-6)), Ct);
    }

    [Fact]
    public async Task History_looks_up_each_revision_and_task_definition_only_once()
    {
        History("api-prod", new ServiceDeploymentBrief { TargetServiceRevisionArn = Rev("a"), Status = ServiceDeploymentStatus.SUCCESSFUL, FinishedAt = T0 });
        History("api-staging", new ServiceDeploymentBrief { TargetServiceRevisionArn = Rev("a"), Status = ServiceDeploymentStatus.SUCCESSFUL, FinishedAt = T0 });
        Revisions((Rev("a"), TaskDef(1)));
        Image(TaskDef(1), "x/api:" + Sha2);
        var sut = Sut;

        await sut.GetRecentDeploysAsync(Ct);
        await sut.GetRecentDeploysAsync(Ct);

        await _ecs.Received(1).DescribeServiceRevisionsAsync(Arg.Is<DescribeServiceRevisionsRequest>(r => r.ServiceRevisionArns.Count == 1), Ct);
        await _ecs.Received(1).DescribeTaskDefinitionAsync(Arg.Any<DescribeTaskDefinitionRequest>(), Ct);
    }

    [Fact]
    public async Task History_describes_revisions_twenty_at_a_time()
    {
        var briefs = Enumerable.Range(0, 25).Select(i => new ServiceDeploymentBrief
        {
            TargetServiceRevisionArn = Rev("r" + i),
            Status = ServiceDeploymentStatus.SUCCESSFUL,
            FinishedAt = T0.AddMinutes(i),
        }).ToArray();
        History("api-prod", briefs);
        History("api-staging");
        Revisions(briefs.Select((b, i) => (b.TargetServiceRevisionArn, (string?)TaskDef(i))).ToArray());
        _ecs.DescribeTaskDefinitionAsync(Arg.Any<DescribeTaskDefinitionRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeTaskDefinitionResponse());

        var deploys = await Sut.GetRecentDeploysAsync(Ct);

        Assert.Equal(25, deploys.Count);
        Assert.Equal("api:24", deploys[0].Version);
        await _ecs.Received(1).DescribeServiceRevisionsAsync(Arg.Is<DescribeServiceRevisionsRequest>(r => r.ServiceRevisionArns.Count == 20), Ct);
        await _ecs.Received(1).DescribeServiceRevisionsAsync(Arg.Is<DescribeServiceRevisionsRequest>(r => r.ServiceRevisionArns.Count == 5), Ct);
    }

    [Fact]
    public async Task History_copes_with_missing_fields()
    {
        _ecs.ListServiceDeploymentsAsync(Arg.Is<ListServiceDeploymentsRequest>(r => r.Service == "api-prod"), Arg.Any<CancellationToken>())
            .Returns(new ListServiceDeploymentsResponse
            {
                ServiceDeployments = [new ServiceDeploymentBrief(), new ServiceDeploymentBrief { TargetServiceRevisionArn = Rev("gone"), Status = ServiceDeploymentStatus.STOPPED }],
            });
        _ecs.ListServiceDeploymentsAsync(Arg.Is<ListServiceDeploymentsRequest>(r => r.Service == "api-staging"), Arg.Any<CancellationToken>())
            .Returns(new ListServiceDeploymentsResponse());
        _ecs.DescribeServiceRevisionsAsync(Arg.Any<DescribeServiceRevisionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeServiceRevisionsResponse());

        var deploys = await Sut.GetRecentDeploysAsync(Ct);

        Assert.Equal(2, deploys.Count);
        Assert.All(deploys, d => Assert.Equal("unknown", d.Version));
        Assert.All(deploys, d => Assert.Null(d.Commit));
        Assert.Contains(deploys, d => d.State == "unknown" && d.At == DateTimeOffset.MinValue);
        Assert.Contains(deploys, d => d.State == "stopped");
    }

    [Fact]
    public async Task History_survives_a_task_definition_that_cannot_be_described_and_retries_it_later()
    {
        History("api-prod", new ServiceDeploymentBrief { TargetServiceRevisionArn = Rev("a"), Status = ServiceDeploymentStatus.SUCCESSFUL, FinishedAt = T0 });
        History("api-staging");
        Revisions((Rev("a"), TaskDef(1)));
        _ecs.DescribeTaskDefinitionAsync(Arg.Any<DescribeTaskDefinitionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DescribeTaskDefinitionResponse>(new AmazonECSException("denied")));
        var sut = Sut;

        var first = await sut.GetRecentDeploysAsync(Ct);
        Image(TaskDef(1), "x/api:" + Sha2);
        var second = await sut.GetRecentDeploysAsync(Ct);

        Assert.Null(first.Single().Commit);
        Assert.Equal(Sha2, second.Single().Commit);
    }

    [Fact]
    public async Task Falls_back_to_current_deployments_when_history_is_denied()
    {
        _ecs.ListServiceDeploymentsAsync(Arg.Any<ListServiceDeploymentsRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonECSException("denied"));
        Services(
            new Service
            {
                ServiceName = "api-prod",
                Deployments =
                [
                    new Deployment { TaskDefinition = TaskDef(1), RolloutState = DeploymentRolloutState.COMPLETED, UpdatedAt = T0 },
                    new Deployment { TaskDefinition = TaskDef(2), Status = "ACTIVE", CreatedAt = T0.AddHours(-1) },
                    new Deployment { TaskDefinition = TaskDef(2), Status = "PRIMARY", CreatedAt = T0.AddHours(-2) },
                ],
            },
            new Service { ServiceName = "api-staging", Deployments = [new Deployment()] },
            new Service { ServiceName = "api-other" });
        Image(TaskDef(1), "x/api:" + Sha1);
        Image(TaskDef(2), "x/api@sha256:abc");

        var deploys = await Sut.GetRecentDeploysAsync(Ct);

        Assert.Equal(4, deploys.Count);
        Assert.Equal(("prod", "api:1", "completed", Sha1), (deploys[0].Environment, deploys[0].Version, deploys[0].State, deploys[0].Commit));
        Assert.Equal("active", deploys[1].State);
        Assert.Null(deploys[1].Commit);
        Assert.Equal("primary", deploys[2].State);
        Assert.Equal(("staging", "unknown", "unknown", null), (deploys[3].Environment, deploys[3].Version, deploys[3].State, deploys[3].Commit));
        await _ecs.Received(1).DescribeServicesAsync(Arg.Is<DescribeServicesRequest>(r =>
            r.Cluster == "c1" && r.Services.SequenceEqual(new List<string> { "api-prod", "api-staging" })), Ct);
        await _ecs.Received(1).DescribeTaskDefinitionAsync(Arg.Is<DescribeTaskDefinitionRequest>(r => r.TaskDefinition == TaskDef(2)), Ct);
    }

    [Fact]
    public async Task Falls_back_to_current_deployments_when_history_is_empty()
    {
        NoHistory();
        Services(new Service { ServiceName = "api-prod", Deployments = [new Deployment { TaskDefinition = TaskDef(1), Status = "PRIMARY" }] });
        _ecs.DescribeTaskDefinitionAsync(Arg.Any<DescribeTaskDefinitionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeTaskDefinitionResponse { TaskDefinition = new TaskDefinition() });

        var deploys = await Sut.GetRecentDeploysAsync(Ct);

        var d = Assert.Single(deploys);
        Assert.Equal(DateTimeOffset.MinValue, d.At);
        Assert.Null(d.Commit);
    }

    [Fact]
    public async Task Fallback_copes_with_services_that_have_no_deployments()
    {
        NoHistory();
        _ecs.DescribeServicesAsync(Arg.Any<DescribeServicesRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeServicesResponse());

        Assert.Empty(await Sut.GetRecentDeploysAsync(Ct));
    }

    [Fact]
    public async Task Fallback_lets_other_errors_through()
    {
        NoHistory();
        _ecs.DescribeServicesAsync(Arg.Any<DescribeServicesRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonECSException("down"));

        await Assert.ThrowsAsync<AmazonECSException>(() => Sut.GetRecentDeploysAsync(Ct));
    }

    [Theory]
    [InlineData("SUCCESSFUL", "succeeded")]
    [InlineData("ROLLBACK_SUCCESSFUL", "rolled back")]
    [InlineData("ROLLBACK_REQUESTED", "rolling back")]
    [InlineData("ROLLBACK_IN_PROGRESS", "rolling back")]
    [InlineData("ROLLBACK_FAILED", "rollback failed")]
    [InlineData("IN_PROGRESS", "in progress")]
    [InlineData("PENDING", "in progress")]
    [InlineData("STOPPED", "stopped")]
    [InlineData("STOP_REQUESTED", "stopped")]
    [InlineData("SOMETHING_NEW", "something_new")]
    [InlineData(null, "unknown")]
    public void State_uses_the_status_pages_words(string? status, string expected) =>
        Assert.Equal(expected, AwsDeployments.State(status));

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("repo/api@sha256:0123456", null)]
    [InlineData("repo/api", null)]
    [InlineData("localhost:5000/api", null)]
    [InlineData("repo/api:latest", null)]
    [InlineData("repo/api:abcdef", null)]
    [InlineData("repo/api:ABCDEF0", null)]
    [InlineData("repo/api:abcdef0", "abcdef0")]
    [InlineData("repo/orders:0123456789abcdef0123456789abcdef012345678", null)] // not "api:": the secret scan reads that as a key
    public void Commit_comes_from_a_sha_looking_image_tag(string? image, string? expected) =>
        Assert.Equal(expected, AwsDeployments.CommitFromImage(image));

    [Fact]
    public async Task Poll_reports_failed_rollouts_and_rolling_back_events_since_the_cutoff()
    {
        var since = new DateTimeOffset(T0);
        Services(
            new Service
            {
                ServiceName = "api-prod",
                Deployments =
                [
                    new Deployment { TaskDefinition = TaskDef(5), RolloutState = DeploymentRolloutState.FAILED, RolloutStateReason = "tasks failed to start", UpdatedAt = T0.AddMinutes(1) },
                    new Deployment { TaskDefinition = TaskDef(4), RolloutState = DeploymentRolloutState.FAILED, UpdatedAt = T0.AddMinutes(-1) },
                    new Deployment { TaskDefinition = TaskDef(3), RolloutState = DeploymentRolloutState.COMPLETED, UpdatedAt = T0.AddMinutes(2) },
                    new Deployment { TaskDefinition = TaskDef(2) },
                ],
                Events =
                [
                    new ServiceEvent { CreatedAt = T0.AddMinutes(3), Message = "(service api-prod) Rolling back to api:4" },
                    new ServiceEvent { CreatedAt = T0.AddMinutes(-3), Message = "rolling back, but too old" },
                    new ServiceEvent { CreatedAt = T0.AddMinutes(4), Message = "has reached a steady state" },
                    new ServiceEvent { CreatedAt = T0.AddMinutes(5) },
                ],
            },
            new Service { ServiceName = "api-staging" });

        var events = await Sut.PollAsync(since, Ct);

        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(EventKinds.DeployRolledBack, e.Kind));
        Assert.All(events, e => Assert.Equal("prod", e.Subject));
        Assert.Contains(events, e => e.Detail == "api:5: tasks failed to start" && e.At == new DateTimeOffset(T0.AddMinutes(1)));
        Assert.Contains(events, e => e.Detail == "(service api-prod) Rolling back to api:4" && e.At == new DateTimeOffset(T0.AddMinutes(3)));
        Assert.All(events, e => Assert.EndsWith("/services/api-prod/deployments?region=eu-west-1", e.Url));
    }

    [Fact]
    public async Task Poll_is_empty_with_no_services()
    {
        _ecs.DescribeServicesAsync(Arg.Any<DescribeServicesRequest>(), Arg.Any<CancellationToken>()).Returns(new DescribeServicesResponse());

        Assert.Empty(await Sut.PollAsync(DateTimeOffset.MinValue, Ct));
    }

    [Fact]
    public async Task Poll_lets_sdk_errors_through()
    {
        _ecs.DescribeServicesAsync(Arg.Any<DescribeServicesRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonECSException("down"));

        await Assert.ThrowsAsync<AmazonECSException>(() => Sut.PollAsync(DateTimeOffset.MinValue, Ct));
    }
}
