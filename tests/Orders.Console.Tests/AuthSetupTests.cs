using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orders.Console.Auth;

namespace Orders.Console.Tests;

/// <summary>The auth wiring itself: which schemes exist, how they pick, and the Google event handlers (no network).</summary>
public sealed class AuthSetupTests
{
    private static ServiceProvider Build(ConsoleOptions options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddConsoleAuth(options);
        return services.BuildServiceProvider();
    }

    private static ConsoleOptions GoogleOptions(string? token = null) => new()
    {
        GoogleClientId = "client-id",
        GoogleClientSecret = "client-secret",
        VerificationToken = token,
    };

    private static DefaultHttpContext Context(string path = "/", string? header = null, string? fetchHeader = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (header is not null)
        {
            context.Request.Headers[VerificationTokenHandler.Header] = header;
        }

        if (fetchHeader is not null)
        {
            context.Request.Headers["X-Console-Fetch"] = fetchHeader;
        }

        return context;
    }

    private static Func<HttpContext, string?> Selector(ServiceProvider sp, string scheme) =>
        sp.GetRequiredService<IOptionsMonitor<PolicySchemeOptions>>().Get(scheme).ForwardDefaultSelector!;

    private static OpenIdConnectOptions Google(ServiceProvider sp) =>
        sp.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(AuthSetup.GoogleScheme);

    private static AuthenticationScheme GoogleScheme(ServiceProvider sp) =>
        sp.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync(AuthSetup.GoogleScheme).GetAwaiter().GetResult()!;

    [Fact]
    public void Auth_on_without_google_or_a_token_refuses_to_start()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddConsoleAuth(new ConsoleOptions()));
        Assert.Contains("CONSOLE_VERIFICATION_TOKEN", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_google_client_id_alone_is_not_enough()
    {
        var options = new ConsoleOptions { GoogleClientId = "client-id" };
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddConsoleAuth(options));
    }

    [Fact]
    public async Task With_auth_off_no_google_scheme_is_registered()
    {
        using var sp = Build(new ConsoleOptions { AuthEnabled = false });
        var schemes = sp.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Null(await schemes.GetSchemeAsync(AuthSetup.GoogleScheme));
    }

    [Fact]
    public async Task Without_google_credentials_only_the_token_challenges()
    {
        using var sp = Build(new ConsoleOptions { VerificationToken = "t" });
        Assert.Null(await sp.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync(AuthSetup.GoogleScheme));
        Assert.Equal(VerificationTokenHandler.SchemeName, Selector(sp, "console-challenge")(Context()));
    }

    [Fact]
    public void Authentication_uses_the_token_when_the_header_is_present_and_the_cookie_otherwise()
    {
        using var sp = Build(GoogleOptions("t"));
        var select = Selector(sp, "console");
        Assert.Equal(VerificationTokenHandler.SchemeName, select(Context(header: "anything")));
        Assert.Equal("Cookies", select(Context()));
    }

    [Theory]
    [InlineData("/", null, null, "Google")]
    [InlineData("/present", null, null, "Google")]
    [InlineData("/api/run", null, null, "VerificationToken")]
    [InlineData("/present", null, "1", "VerificationToken")]
    [InlineData("/present", "x", null, "VerificationToken")]
    public void Challenge_goes_to_google_only_for_a_page_navigation(string path, string? header, string? fetch, string expected)
    {
        using var sp = Build(GoogleOptions("t"));
        Assert.Equal(expected, Selector(sp, "console-challenge")(Context(path, header, fetch)));
    }

    [Fact]
    public void Google_is_configured_for_code_flow_with_pkce_and_the_email_name_claim()
    {
        using var sp = Build(GoogleOptions());
        var o = Google(sp);
        Assert.Equal("https://accounts.google.com", o.Authority);
        Assert.Equal("client-id", o.ClientId);
        Assert.Equal("client-secret", o.ClientSecret);
        Assert.Equal("/signin-oidc", o.CallbackPath.Value);
        Assert.Equal("code", o.ResponseType);
        Assert.True(o.UsePkce);
        Assert.Equal(["openid", "email", "profile"], o.Scope);
        Assert.False(o.MapInboundClaims);
        Assert.False(o.SaveTokens);
        Assert.Equal("email", o.TokenValidationParameters.NameClaimType);
    }

    [Fact]
    public async Task The_redirect_to_google_preselects_the_hosted_domain()
    {
        using var sp = Build(GoogleOptions());
        var o = Google(sp);
        var context = new RedirectContext(Context(), GoogleScheme(sp), o, new AuthenticationProperties())
        {
            ProtocolMessage = new Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectMessage(),
        };

        await o.Events.OnRedirectToIdentityProvider(context);

        Assert.Equal("billigmeier.org", context.ProtocolMessage.GetParameter("hd"));
    }

    [Theory]
    [InlineData("billigmeier.org", "josh@billigmeier.org", "true", false)]
    [InlineData("billigmeier.org", "josh@billigmeier.org", "false", true)]
    [InlineData("example.com", "josh@example.com", "true", true)]
    [InlineData(null, "josh@gmail.com", "true", true)]
    public async Task A_validated_token_from_the_wrong_account_fails_the_sign_in(string? hd, string email, string verified, bool fails)
    {
        using var sp = Build(GoogleOptions());
        var o = Google(sp);
        var claims = new List<Claim> { new("email", email), new("email_verified", verified) };
        if (hd is not null)
        {
            claims.Add(new Claim("hd", hd));
        }

        var context = new TokenValidatedContext(Context(), GoogleScheme(sp), o, new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), new AuthenticationProperties());

        await o.Events.OnTokenValidated(context);

        Assert.Equal(fails, context.Result?.Failure is not null);
        if (fails)
        {
            Assert.Contains("billigmeier.org", context.Result!.Failure!.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_remote_failure_answers_403_with_the_reason_and_stops_the_pipeline()
    {
        using var sp = Build(GoogleOptions());
        var o = Google(sp);
        var http = Context();
        http.Response.Body = new MemoryStream();
        var context = new RemoteFailureContext(http, GoogleScheme(sp), o, new InvalidOperationException("access_denied"));

        await o.Events.OnRemoteFailure(context);

        Assert.Equal(StatusCodes.Status403Forbidden, http.Response.StatusCode);
        Assert.Equal("text/plain", http.Response.ContentType);
        Assert.True(context.Result?.Handled);
        http.Response.Body.Position = 0;
        Assert.Equal("Sign-in failed: access_denied", await new StreamReader(http.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_identity_log_scope_names_the_user_or_says_anonymous()
    {
        var scopes = new List<object?>();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(new ScopeCapture(scopes)));
        using var sp = services.BuildServiceProvider();

        var app = new ApplicationBuilder(sp);
        app.UseIdentityLogScope();
        app.Run(context =>
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("t").Log(LogLevel.Information, default, "inside", null, static (s, _) => s);
            return Task.CompletedTask;
        });
        var pipeline = app.Build();

        foreach (var user in new ClaimsPrincipal[]
                 {
                     new(),
                     new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "josh@billigmeier.org")], "test")),
                     new(new ClaimsIdentity([], "test")),
                 })
        {
            var context = new DefaultHttpContext { RequestServices = sp, User = user };
            await pipeline(context);
        }

        Assert.Equal(["anonymous", "josh@billigmeier.org", "unknown"], scopes);
    }

    [Fact]
    public async Task Signing_out_clears_the_cookie_and_goes_home()
    {
        using var factory = ConsoleFactory.WithTokenAuth();
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(VerificationTokenHandler.Header, ConsoleFactory.Token);

        var response = await client.GetAsync("/signout", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("orders-console=", StringComparison.Ordinal));
        Assert.Contains("expires=Thu, 01 Jan 1970", cookie, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Records the "Identity" value of every scope that is active when something is logged.</summary>
    private sealed class ScopeCapture(List<object?> sink) : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(ScopeCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => owner._scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner._scopes.ForEachScope(
                    (scope, list) =>
                    {
                        if (scope is Dictionary<string, object> d && d.TryGetValue("Identity", out var identity))
                        {
                            list.Add(identity);
                        }
                    },
                    owner.Sink);
        }

        private List<object?> Sink => sink;
    }
}
