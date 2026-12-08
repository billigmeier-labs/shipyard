using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Orders.Console.Scenarios;

namespace Orders.Console.Tests;

/// <summary>
/// The console in fake mode without sign-in, with the background collector off and a clock the test controls, so a page
/// can be requested in exactly the state the test builds (the engine, events and fake world are all in the same process).
/// </summary>
public sealed class PageFactory : WebApplicationFactory<Program>
{
    private readonly Action<IServiceCollection>? _configure;

    public PageFactory(Action<IServiceCollection>? configure = null, FakeTimeProvider? time = null, bool collector = false)
    {
        _configure = configure;
        Time = time ?? new FakeTimeProvider(new DateTimeOffset(2026, 11, 8, 15, 0, 0, TimeSpan.Zero));
        Collector = collector;
    }

    public FakeTimeProvider Time { get; }

    private bool Collector { get; }

    public T Get<T>()
        where T : notnull => Services.GetRequiredService<T>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("CONSOLE_FAKES", "true");
        builder.UseSetting("CONSOLE_AUTH", "off");
        builder.ConfigureTestServices(services =>
        {
            if (!Collector)
            {
                services.RemoveAll<IHostedService>();
            }

            services.AddSingleton<TimeProvider>(Time);
            _configure?.Invoke(services);
        });
    }
}

/// <summary>Runs the real actions, after an optional hook (to hold an action open, or make it fail).</summary>
public sealed class HookedActions(IScenarioActions inner) : IScenarioActions
{
    public Func<string, Task>? Before { get; set; }

    public IReadOnlySet<string> Kinds => inner.Kinds;

    public async Task<ActionOutcome> ExecuteAsync(string kind, IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        if (Before is { } before)
        {
            await before(kind);
        }

        return await inner.ExecuteAsync(kind, args, ct);
    }
}
