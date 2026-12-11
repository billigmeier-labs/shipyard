using System.Text;
using System.Text.Json.Nodes;
using Amazon.AppConfig;
using Amazon.AppConfig.Model;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Integrations.Aws;

namespace Orders.Console.Tests;

public sealed class AwsFeatureFlagsTests
{
    private const string Doc = """
        { "flags": { "searchV2": { "name": "searchV2" }, "faultSlowSearch": { "name": "Slow search", "_description": " Adds latency " } },
          "values": { "searchV2": { "enabled": true } },
          "version": "1" }
        """;

    private static readonly ConsoleOptions Options = new()
    {
        AppConfigApplication = "shipyard",
        AppConfigEnvironment = "prod",
        AppConfigProfile = "feature-flags",
        AppConfigDeploymentStrategy = "shipyard-instant",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAmazonAppConfig _appConfig = Substitute.For<IAmazonAppConfig>();

    private void Ids(string? app = "shipyard", string? env = "prod", string? profile = "feature-flags", string? strategy = "shipyard-instant")
    {
        _appConfig.ListApplicationsAsync(Arg.Any<ListApplicationsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListApplicationsResponse { Items = app is null ? null : [new Application { Id = "app01", Name = app }] });
        _appConfig.ListEnvironmentsAsync(Arg.Any<ListEnvironmentsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListEnvironmentsResponse { Items = env is null ? null : [new Amazon.AppConfig.Model.Environment { Id = "env01", Name = env }] });
        _appConfig.ListConfigurationProfilesAsync(Arg.Any<ListConfigurationProfilesRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListConfigurationProfilesResponse { Items = profile is null ? null : [new ConfigurationProfileSummary { Id = "prf01", Name = profile }] });
        _appConfig.ListDeploymentStrategiesAsync(Arg.Any<ListDeploymentStrategiesRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListDeploymentStrategiesResponse { Items = strategy is null ? null : [new DeploymentStrategy { Id = "str01", Name = strategy }] });
    }

    private void Latest(int? version, string? content)
    {
        _appConfig.ListHostedConfigurationVersionsAsync(Arg.Any<ListHostedConfigurationVersionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListHostedConfigurationVersionsResponse { Items = version is null ? [] : [new HostedConfigurationVersionSummary { VersionNumber = version }] });
        _appConfig.GetHostedConfigurationVersionAsync(Arg.Any<GetHostedConfigurationVersionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => new GetHostedConfigurationVersionResponse { Content = new MemoryStream(Encoding.UTF8.GetBytes(content ?? string.Empty)) });
    }

    private AwsFeatureFlags Flags(ConsoleOptions? options = null) => new(_appConfig, options ?? Options);

    [Fact]
    public async Task Get_flags_reads_the_latest_version_and_parses_it()
    {
        Ids();
        Latest(4, Doc);
        using var flags = Flags();

        var result = await flags.GetFlagsAsync(Ct);

        Assert.Equal(["faultSlowSearch", "searchV2"], result.Select(f => f.Name));
        Assert.False(result[0].Enabled);
        Assert.Equal("Adds latency", result[0].Description);
        Assert.True(result[1].Enabled);
        await _appConfig.Received(1).ListHostedConfigurationVersionsAsync(
            Arg.Is<ListHostedConfigurationVersionsRequest>(r => r.ApplicationId == "app01" && r.ConfigurationProfileId == "prf01" && r.MaxResults == 1), Ct);
        await _appConfig.Received(1).GetHostedConfigurationVersionAsync(
            Arg.Is<GetHostedConfigurationVersionRequest>(r => r.ApplicationId == "app01" && r.ConfigurationProfileId == "prf01" && r.VersionNumber == 4), Ct);
    }

    [Fact]
    public async Task Get_flags_is_empty_when_no_version_exists()
    {
        Ids();
        Latest(null, null);
        using var flags = Flags();

        Assert.Empty(await flags.GetFlagsAsync(Ct));
        await _appConfig.DidNotReceiveWithAnyArgs().GetHostedConfigurationVersionAsync(default!, Ct);
    }

    [Fact]
    public async Task Get_flags_is_empty_when_items_are_missing()
    {
        Ids();
        _appConfig.ListHostedConfigurationVersionsAsync(Arg.Any<ListHostedConfigurationVersionsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListHostedConfigurationVersionsResponse());
        using var flags = Flags();

        Assert.Empty(await flags.GetFlagsAsync(Ct));
    }

    [Fact]
    public async Task Resolving_ids_happens_once_and_matches_by_id_too()
    {
        Ids(app: "other");
        _appConfig.ListApplicationsAsync(Arg.Any<ListApplicationsRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ListApplicationsResponse { Items = [new Application { Id = "ship01", Name = "renamed" }] });
        Latest(1, Doc);
        using var flags = Flags(new ConsoleOptions { AppConfigApplication = "ship01" });

        await flags.GetFlagsAsync(Ct);
        await flags.GetFlagsAsync(Ct);

        await _appConfig.Received(1).ListApplicationsAsync(Arg.Is<ListApplicationsRequest>(r => r.MaxResults == 50), Ct);
        await _appConfig.Received(1).ListEnvironmentsAsync(Arg.Is<ListEnvironmentsRequest>(r => r.ApplicationId == "ship01"), Ct);
    }

    [Theory]
    [InlineData("app", "No AppConfig application shipyard.")]
    [InlineData("env", "No AppConfig environment prod.")]
    [InlineData("profile", "No AppConfig profile feature-flags.")]
    [InlineData("strategy", "No AppConfig deployment strategy shipyard-instant.")]
    public async Task Missing_ids_are_reported(string missing, string message)
    {
        Ids(app: missing == "app" ? null : "shipyard", env: missing == "env" ? null : "prod",
            profile: missing == "profile" ? null : "feature-flags", strategy: missing == "strategy" ? null : "shipyard-instant");
        Latest(1, Doc);
        using var flags = Flags();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => flags.GetFlagsAsync(Ct));

        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public async Task Built_in_strategies_are_used_without_listing()
    {
        Ids();
        Latest(1, Doc);
        _appConfig.CreateHostedConfigurationVersionAsync(Arg.Any<CreateHostedConfigurationVersionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateHostedConfigurationVersionResponse { VersionNumber = 2 });
        using var flags = Flags(new ConsoleOptions { AppConfigDeploymentStrategy = "AppConfig.AllAtOnce" });

        await flags.SetFlagAsync("searchV2", false, Ct);

        await _appConfig.DidNotReceiveWithAnyArgs().ListDeploymentStrategiesAsync(default!, Ct);
        await _appConfig.Received(1).StartDeploymentAsync(Arg.Is<StartDeploymentRequest>(r => r.DeploymentStrategyId == "AppConfig.AllAtOnce"), Ct);
    }

    [Fact]
    public async Task Set_flag_writes_a_new_version_and_deploys_it()
    {
        Ids();
        Latest(4, Doc);
        string? body = null;
        _appConfig.CreateHostedConfigurationVersionAsync(Arg.Any<CreateHostedConfigurationVersionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                body = new StreamReader(call.Arg<CreateHostedConfigurationVersionRequest>().Content).ReadToEnd();
                return new CreateHostedConfigurationVersionResponse { VersionNumber = 5 };
            });
        using var flags = Flags();

        await flags.SetFlagAsync("faultSlowSearch", true, Ct);

        var written = JsonNode.Parse(body!)!;
        Assert.True(written["values"]!["faultSlowSearch"]!["enabled"]!.GetValue<bool>());
        Assert.True(written["values"]!["searchV2"]!["enabled"]!.GetValue<bool>());
        await _appConfig.Received(1).CreateHostedConfigurationVersionAsync(Arg.Is<CreateHostedConfigurationVersionRequest>(r =>
            r.ApplicationId == "app01" && r.ConfigurationProfileId == "prf01" && r.ContentType == "application/json"
            && r.LatestVersionNumber == 4 && r.Description == "demo console: faultSlowSearch=true"), Ct);
        await _appConfig.Received(1).StartDeploymentAsync(Arg.Is<StartDeploymentRequest>(r =>
            r.ApplicationId == "app01" && r.EnvironmentId == "env01" && r.ConfigurationProfileId == "prf01"
            && r.ConfigurationVersion == "5" && r.DeploymentStrategyId == "str01" && r.Description == "demo console: faultSlowSearch=True"), Ct);
    }

    [Fact]
    public async Task Set_flag_deploys_version_zero_when_aws_returns_no_version_number()
    {
        Ids();
        Latest(1, Doc);
        _appConfig.CreateHostedConfigurationVersionAsync(Arg.Any<CreateHostedConfigurationVersionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CreateHostedConfigurationVersionResponse());
        using var flags = Flags();

        await flags.SetFlagAsync("searchV2", false, Ct);

        await _appConfig.Received(1).StartDeploymentAsync(Arg.Is<StartDeploymentRequest>(r => r.ConfigurationVersion == "0"), Ct);
    }

    [Fact]
    public async Task Set_flag_without_a_profile_version_says_so_and_stays_usable()
    {
        Ids();
        Latest(null, null);
        using var flags = Flags();

        await Assert.ThrowsAsync<InvalidOperationException>(() => flags.SetFlagAsync("searchV2", true, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => flags.SetFlagAsync("searchV2", true, Ct));

        await _appConfig.DidNotReceiveWithAnyArgs().CreateHostedConfigurationVersionAsync(default!, Ct);
    }

    [Fact]
    public async Task Set_flag_lets_sdk_errors_through_and_releases_the_lock()
    {
        Ids();
        Latest(1, Doc);
        _appConfig.CreateHostedConfigurationVersionAsync(Arg.Any<CreateHostedConfigurationVersionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ConflictException("stale"));
        using var flags = Flags();

        await Assert.ThrowsAsync<ConflictException>(() => flags.SetFlagAsync("searchV2", true, Ct));
        await Assert.ThrowsAsync<ConflictException>(() => flags.SetFlagAsync("searchV2", true, Ct));

        await _appConfig.DidNotReceiveWithAnyArgs().StartDeploymentAsync(default!, Ct);
    }

    [Fact]
    public async Task Get_flags_lets_sdk_errors_through()
    {
        _appConfig.ListApplicationsAsync(Arg.Any<ListApplicationsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AmazonAppConfigException("denied"));
        using var flags = Flags();

        await Assert.ThrowsAsync<AmazonAppConfigException>(() => flags.GetFlagsAsync(Ct));
    }

    [Fact]
    public void Parse_handles_missing_pieces()
    {
        Assert.Empty(AwsFeatureFlags.Parse(null));
        Assert.Empty(AwsFeatureFlags.Parse(JsonNode.Parse("""{ "values": {} }""")));

        var noValues = AwsFeatureFlags.Parse(JsonNode.Parse("""{ "flags": { "x": {} } }"""));

        Assert.Single(noValues);
        Assert.False(noValues[0].Enabled);
    }

    [Fact]
    public void Description_prefers_appconfig_text_then_known_then_display_name()
    {
        Assert.Equal("from config", AwsFeatureFlags.Description("x", JsonNode.Parse("""{ "_description": "from config", "description": "d" }""")));
        Assert.Equal("d", AwsFeatureFlags.Description("x", JsonNode.Parse("""{ "_description": "  ", "description": " d " }""")));
        Assert.Equal("Nice name", AwsFeatureFlags.Description("x", JsonNode.Parse("""{ "name": "Nice name" }""")));
        Assert.Null(AwsFeatureFlags.Description("x", JsonNode.Parse("""{ "name": "x" }""")));
        Assert.Null(AwsFeatureFlags.Description("x", JsonNode.Parse("""{ "name": 5, "description": 6 }""")));
        Assert.Null(AwsFeatureFlags.Description("x", null));
    }

    [Fact]
    public void With_flag_creates_missing_values_and_does_not_mutate_the_input()
    {
        var doc = JsonNode.Parse("""{ "flags": { "a": {}, "b": {} } }""")!;

        var updated = AwsFeatureFlags.WithFlag(doc, "a", true);
        var again = AwsFeatureFlags.WithFlag(JsonNode.Parse("""{ "flags": { "a": {} }, "values": { "a": 3 } }"""), "a", false);

        Assert.True(updated["values"]!["a"]!["enabled"]!.GetValue<bool>());
        Assert.Null(doc["values"]);
        Assert.False(again["values"]!["a"]!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void With_flag_rejects_a_missing_document_and_unknown_flags()
    {
        Assert.Throws<InvalidOperationException>(() => AwsFeatureFlags.WithFlag(null, "a", true));
        var ex = Assert.Throws<InvalidOperationException>(() => AwsFeatureFlags.WithFlag(JsonNode.Parse("""{ "flags": { "a": {} } }"""), "nope", true));
        Assert.Equal("No feature flag called nope.", ex.Message);
        Assert.Throws<InvalidOperationException>(() => AwsFeatureFlags.WithFlag(JsonNode.Parse("""{ "values": {} }"""), "a", true));
    }
}
