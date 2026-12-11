using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Orders.Console.Integrations;
using Orders.Console.Integrations.Aws;
using Orders.Console.Integrations.GitHub;
using Orders.Console.Integrations.Http;

namespace Orders.Console.Tests;

/// <summary>Start-up decisions in Program.cs that depend on configuration.</summary>
public sealed class ProgramTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Turning_auth_off_is_only_allowed_with_fakes()
    {
        using var factory = new ConsoleFactory(new Dictionary<string, string> { ["CONSOLE_AUTH"] = "off" });

        var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());

        Assert.Equal("CONSOLE_AUTH=off is only allowed with CONSOLE_FAKES=true.", ex.Message);
    }

    [Fact]
    public async Task Real_mode_wires_the_github_and_aws_adapters_without_calling_either()
    {
        // The collector is left out, so nothing polls GitHub or AWS; the adapters are built but never asked anything.
        using var factory = new RealModeFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", Ct)).StatusCode);

        var sp = factory.Services;
        Assert.IsType<GitHubService>(sp.GetRequiredService<IGitHubService>());
        Assert.IsType<AwsMonitoring>(sp.GetRequiredService<IMonitoringService>());
        Assert.IsType<AwsDeployments>(sp.GetRequiredService<IDeploymentService>());
        Assert.IsType<AwsCost>(sp.GetRequiredService<ICostService>());
        Assert.IsType<AwsDemoRuns>(sp.GetRequiredService<IDemoRuns>());
        Assert.IsType<AwsFeatureFlags>(sp.GetRequiredService<IFeatureFlagService>());
        Assert.IsType<AwsLoadGenerator>(sp.GetRequiredService<ILoadGenerator>());
        Assert.IsType<EnvironmentProbe>(sp.GetRequiredService<IEnvironmentProbe>());
        Assert.Equal(3, sp.GetServices<IEventSource>().Count());
    }

    private sealed class RealModeFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("CONSOLE_VERIFICATION_TOKEN", "test-token-123");
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        }
    }

    [Fact]
    public async Task Data_protection_keys_can_be_kept_in_a_directory()
    {
        var keys = Directory.CreateTempSubdirectory("console-keys");
        try
        {
            using var factory = new ConsoleFactory(new Dictionary<string, string>
            {
                ["CONSOLE_FAKES"] = "true",
                ["CONSOLE_AUTH"] = "off",
                ["DATAPROTECTION_KEYS_PATH"] = keys.FullName,
            });
            using var client = factory.CreateClient();

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/present", Ct)).StatusCode);
        }
        finally
        {
            keys.Delete(true);
        }
    }
}
