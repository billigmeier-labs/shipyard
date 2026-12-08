using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Integrations;

namespace Orders.Console.Tests;

/// <summary>The Status page's panels when what they read fails, is missing or is unusual.</summary>
public sealed class StatusPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static T Failing<T>(Action<T> setup)
        where T : class
    {
        var service = Substitute.For<T>();
        setup(service);
        return service;
    }

    private static InvalidOperationException Boom(string what) => new($"{what} is unreachable");

    [Fact]
    public async Task Every_panel_says_what_went_wrong_when_its_source_fails()
    {
        var probe = Failing<IEnvironmentProbe>(p => p.CheckAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(Boom("health check")));
        var monitoring = Failing<IMonitoringService>(m =>
        {
            m.GetAlarmsAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("alarms"));
            m.GetRecentErrorsAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("logs"));
            m.GetTrafficAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("traffic"));
        });
        var github = Failing<IGitHubService>(g => g.GetActivityAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("github")));
        var deploys = Failing<IDeploymentService>(d => d.GetRecentDeploysAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("deploys")));
        var cost = Failing<ICostService>(c => c.GetCostAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("cost")));
        var flags = Failing<IFeatureFlagService>(f => f.GetFlagsAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("flags")));
        var load = Failing<ILoadGenerator>(l => l.GetStatusAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("load generator")));
        using var factory = new PageFactory(s =>
        {
            s.AddSingleton(probe);
            s.AddSingleton(monitoring);
            s.AddSingleton(github);
            s.AddSingleton(deploys);
            s.AddSingleton(cost);
            s.AddSingleton(flags);
            s.AddSingleton(load);
        });
        using var client = factory.CreateClient();

        var page = await client.GetStringAsync("/?handler=Live", Ct);

        foreach (var what in new[] { "health check", "alarms", "logs", "github", "deploys", "cost", "flags", "load generator" })
        {
            Assert.Contains($"{what} is unreachable", page, StringComparison.Ordinal);
        }

        Assert.Contains("data-health=\"unknown\"", page, StringComparison.Ordinal);
        Assert.Equal(7, CountOf(page, "data-testid=\"panel-error\""));
    }

    [Fact]
    public async Task Unusual_but_valid_data_still_renders()
    {
        var probe = Failing<IEnvironmentProbe>(p =>
        {
            p.CheckAsync("prod", Arg.Any<CancellationToken>()).Returns(new EnvironmentHealth("prod", "https://demo.joshb.app", true, "Ready", "1.4.2", "abc1234", TimeSpan.FromMilliseconds(42)));
            p.CheckAsync("staging", Arg.Any<CancellationToken>()).Returns(new EnvironmentHealth("staging", "https://staging.demo.joshb.app", false, "Not ready", null, null, null));
        });
        var monitoring = Failing<IMonitoringService>(m =>
        {
            m.GetAlarmsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AlarmState>>([]));
            m.GetRecentErrorsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<LogLine>>([]));
            m.GetTrafficAsync(Arg.Any<CancellationToken>()).ThrowsAsync(Boom("traffic"));
        });
        var now = new DateTimeOffset(2026, 11, 8, 15, 0, 0, TimeSpan.Zero);
        var deploys = Failing<IDeploymentService>(d => d.GetRecentDeploysAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<DeployRecord>>(
        [
            new DeployRecord("prod", "1.4.2", "succeeded", now, null, "0123456789abcdef"),
            new DeployRecord("prod", "1.4.1", "rolled back", now.AddHours(-1), null),
            new DeployRecord("staging", "1.4.3", "in progress", now.AddHours(-2), null, "abc"),
        ])));
        var load = Failing<ILoadGenerator>(l => l.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new LoadStatus(true, "peak", now, now.AddMinutes(5), "task-1")));
        var flags = Failing<IFeatureFlagService>(f => f.GetFlagsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<FeatureFlag>>([])));
        using var factory = new PageFactory(s =>
        {
            s.AddSingleton(probe);
            s.AddSingleton(monitoring);
            s.AddSingleton(deploys);
            s.AddSingleton(load);
            s.AddSingleton(flags);
            // No repository configured: commits are shown but not linked.
            s.AddSingleton(new ConsoleOptions { Fakes = true, AuthEnabled = false, GitHubRepository = "" });
        });
        using var client = factory.CreateClient();

        var page = await client.GetStringAsync("/?handler=Live", Ct);

        Assert.Contains("data-testid=\"traffic-error\"", page, StringComparison.Ordinal);
        Assert.Contains("Traffic: traffic is unreachable", page, StringComparison.Ordinal);
        Assert.Contains("data-health=\"down\"", page, StringComparison.Ordinal);
        Assert.Contains("No alarms found.", page, StringComparison.Ordinal);
        Assert.Contains("No errors in the last 30 minutes.", page, StringComparison.Ordinal);
        Assert.Contains("data-load-running=\"true\"", page, StringComparison.Ordinal);
        Assert.Contains("<strong>peak</strong>", page, StringComparison.Ordinal);
        Assert.Contains("1 rolled back", page, StringComparison.Ordinal);
        // A long commit is cut to seven characters, shown as plain text; a deploy without one shows its version.
        Assert.Contains("title=\"0123456789abcdef\">0123456</span>", page, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"deploy-commit\">1.4.1</span>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("/commit/", page, StringComparison.Ordinal);
    }

    private static int CountOf(string text, string needle)
    {
        var count = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
