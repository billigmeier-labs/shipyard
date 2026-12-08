using Orders.LoadGenerator;

namespace Orders.UnitTests;

public class LoadGeneratorTests
{
    private static LoadSettings Settings(params (string Name, string Value)[] env) =>
        LoadSettings.From(name => env.FirstOrDefault(e => e.Name == name).Value);

    [Theory]
    [InlineData(0, 100)]
    [InlineData(19, 81)]
    [InlineData(20, 0)]
    [InlineData(500, 0)]
    public void Restock_QuantityFor_TopsUpProductsBelowTwenty(int stock, int expected) =>
        Assert.Equal(expected, Restock.QuantityFor(stock));

    [Fact]
    public void Settings_Defaults_NormalForFiveMinutesAgainstLocalhost()
    {
        var settings = Settings();

        Assert.Equal(new Uri("http://localhost:8080/"), settings.TargetBaseUrl);
        Assert.Equal(LoadScenario.Normal, settings.Scenario);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.Duration);
    }

    [Fact]
    public void Settings_FromEnvironment()
    {
        var settings = Settings(("TARGET_BASE_URL", "https://staging.demo.joshb.app"), ("SCENARIO", "Spike"), ("DURATION_MINUTES", "2.5"));

        Assert.Equal(new Uri("https://staging.demo.joshb.app/"), settings.TargetBaseUrl);
        Assert.Equal(LoadScenario.Spike, settings.Scenario);
        Assert.Equal(TimeSpan.FromSeconds(150), settings.Duration);
    }

    [Fact]
    public void Settings_SoakDefaultsToThirtyMinutes() =>
        Assert.Equal(TimeSpan.FromMinutes(30), Settings(("SCENARIO", "soak")).Duration);

    [Theory]
    [InlineData("SCENARIO", "chaos")]
    [InlineData("SCENARIO", "7")]
    [InlineData("DURATION_MINUTES", "0")]
    [InlineData("DURATION_MINUTES", "soon")]
    [InlineData("TARGET_BASE_URL", "ftp://example.com")]
    [InlineData("TARGET_BASE_URL", "not a url")]
    public void Settings_Invalid_Throws(string name, string value) =>
        Assert.Throws<ArgumentException>(() => Settings((name, value)));

    [Theory]
    [InlineData(LoadScenario.Normal, 5)]
    [InlineData(LoadScenario.Soak, 5)]
    [InlineData(LoadScenario.Peak, 25)]
    public void Phases_SteadyScenarios_OneRateForTheWholeRun(LoadScenario scenario, double rps)
    {
        var phase = Assert.Single(LoadPlan.Phases(scenario, TimeSpan.FromMinutes(10)));

        Assert.Equal(new Phase(TimeSpan.FromMinutes(10), rps), phase);
    }

    [Fact]
    public void Phases_Spike_SixtySecondBurstInTheMiddle()
    {
        var phases = LoadPlan.Phases(LoadScenario.Spike, TimeSpan.FromMinutes(5));

        Assert.Equal(
            [new(TimeSpan.FromSeconds(120), 5), new(TimeSpan.FromSeconds(60), 60), new(TimeSpan.FromSeconds(120), 5)],
            phases);
    }

    [Fact]
    public void Phases_ShortSpike_BurstIsHalfTheRun()
    {
        var phases = LoadPlan.Phases(LoadScenario.Spike, TimeSpan.FromSeconds(60));

        Assert.Equal(TimeSpan.FromSeconds(30), phases[1].Duration);
        Assert.Equal(TimeSpan.FromSeconds(60), phases.Aggregate(TimeSpan.Zero, (sum, p) => sum + p.Duration));
    }

    [Fact]
    public void Journeys_SharesAddUpAndRatesHitTheTarget()
    {
        Assert.Equal(1.0, LoadPlan.Journeys.Sum(j => j.ShareOfRequests), 6);
        var rps = LoadPlan.Journeys.Sum(j => LoadPlan.JourneysPerSecond(j, LoadPlan.NormalRps) * j.RequestsPerRun);
        Assert.Equal(LoadPlan.NormalRps, rps, 6);
    }

    [Theory]
    [InlineData("Pending", 0.9, "Paid")]
    [InlineData("Pending", 0.1, "Cancelled")]
    [InlineData("Paid", 0.9, "Shipped")]
    [InlineData("Paid", 0.1, "Cancelled")]
    [InlineData("Shipped", 0.1, "Delivered")]
    [InlineData("Delivered", 0.5, null)]
    [InlineData("Cancelled", 0.5, null)]
    public void NextStatus_FollowsTheLifecycle(string status, double roll, string? expected) =>
        Assert.Equal(expected, Journeys.NextStatus(status, roll));

    [Fact]
    public void SearchTerms_AQuarterAreMultiWord()
    {
        var catalog = new Catalog
        {
            Customers = [new Customer(Guid.NewGuid(), "Ada Lovelace")],
            Products = [new Product(Guid.NewGuid(), "SKU-0001", "Classic Backpack", 10)],
            Orders = [new OrderSummary(Guid.NewGuid(), Guid.NewGuid(), "Pending")],
        };
        var journeys = new Journeys(new OrdersApi(new HttpClient(), new LoadStats()), catalog, new Random(1));

        var terms = Enumerable.Range(0, 4000).Select(_ => journeys.SearchTerm()).ToList();

        var multiWord = terms.Count(t => t.Contains(' ', StringComparison.Ordinal)) / (double)terms.Count;
        Assert.InRange(multiWord, 0.22, 0.28);
        Assert.Contains(terms, t => t == catalog.Orders[0].Id.ToString()[..8]);
    }

    [Fact]
    public void Stats_CountsFailuresAsFiveHundredsAndNoResponse()
    {
        var stats = new LoadStats();
        stats.Record("GET /search", 200, TimeSpan.FromMilliseconds(5));
        stats.Record("GET /search", 409, TimeSpan.FromMilliseconds(5));
        stats.Record("GET /search", 500, TimeSpan.FromMilliseconds(5));
        stats.Record("GET /search", 0, TimeSpan.FromMilliseconds(5), "HttpRequestException");

        Assert.Equal((4, 2), (stats.Total, stats.Failed));
        var summary = stats.Summary(new LoadSettings(new Uri("http://x/"), LoadScenario.Normal, TimeSpan.FromMinutes(1)), TimeSpan.FromMinutes(1));
        Assert.Contains("failed (5xx or no response) 2 = 50.00%", summary, StringComparison.Ordinal);
        Assert.Contains("GET /search", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Journeys_SendTheirNameInXJourney()
    {
        var handler = new RecordingHandler();
        var api = new OrdersApi(new HttpClient(handler) { BaseAddress = new Uri("http://api/") }, new LoadStats());
        var catalog = new Catalog
        {
            Customers = [new Customer(Guid.NewGuid(), "Ada Lovelace")],
            Products = [new Product(Guid.NewGuid(), "SKU-0001", "Classic Backpack", 10)],
            Orders = [],
        };
        var journeys = new Journeys(api, catalog, new Random(1));

        await journeys.SearchAsync(TestContext.Current.CancellationToken);
        await journeys.CreateOrderAsync(TestContext.Current.CancellationToken);
        await Restock.RunAsync(api, [new Product(Guid.NewGuid(), "SKU-0002", "Kettle", 1)], _ => { }, TestContext.Current.CancellationToken);

        Assert.Equal(
            [("GET", Journeys.Search), ("POST", Journeys.CreateOrder), ("POST", Catalog.Setup)],
            handler.Seen);
        Assert.Contains(LoadPlan.Journeys, j => j.Name == Journeys.Search);
    }

    private static readonly string CustomersJson = $$"""[{ "id": "{{Guid.NewGuid()}}", "name": "Ada" }]""";
    private static readonly string ProductsJson = $$"""[{ "id": "{{Guid.NewGuid()}}", "sku": "SKU-1", "name": "Kettle", "stock": 3 }]""";
    private const string OrdersJson = """{ "items": [], "totalCount": 0 }""";

    private static OrdersApi ApiWith(Func<HttpRequestMessage, HttpResponseMessage> answer, LoadStats? stats = null) =>
        new(new HttpClient(new FuncHandler(answer)) { BaseAddress = new Uri("http://api/") }, stats ?? new LoadStats());

    private static HttpResponseMessage Json(string json) =>
        new(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage CatalogAnswer(HttpRequestMessage r, System.Net.HttpStatusCode? ordersStatus = null, string? customers = null, string? products = null) =>
        r.RequestUri!.AbsolutePath switch
        {
            "/api/customers" => Json(customers ?? CustomersJson),
            "/api/products" => Json(products ?? ProductsJson),
            _ => ordersStatus is { } status ? new HttpResponseMessage(status) : Json(OrdersJson),
        };

    [Fact]
    public async Task Catalog_Load_ReadsCustomersProductsAndOrders()
    {
        var catalog = await Catalog.LoadAsync(ApiWith(r => CatalogAnswer(r)), TestContext.Current.CancellationToken);

        Assert.Equal("Ada", Assert.Single(catalog.Customers).Name);
        Assert.Equal("SKU-1", Assert.Single(catalog.Products).Sku);
        Assert.Empty(catalog.Orders);
    }

    [Fact]
    public async Task Catalog_Load_ReportsEveryStatusWhenARequestFails()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Catalog.LoadAsync(ApiWith(r => CatalogAnswer(r, System.Net.HttpStatusCode.BadGateway)), TestContext.Current.CancellationToken));

        Assert.Equal("Could not read the catalog (customers 200, products 200, orders 502).", ex.Message);
    }

    [Theory]
    [InlineData("[]", null)]
    [InlineData(null, "[]")]
    public async Task Catalog_Load_NoCustomersOrProducts_SuggestsSeedData(string? customers, string? products)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Catalog.LoadAsync(ApiWith(r => CatalogAnswer(r, null, customers, products)), TestContext.Current.CancellationToken));

        Assert.Equal("The target has no customers or products. Is SEED_DATA=true?", ex.Message);
    }

    [Fact]
    public async Task Catalog_Load_NullOrdersBody_MeansNoOrders()
    {
        var catalog = await Catalog.LoadAsync(
            ApiWith(r => r.RequestUri!.AbsolutePath == "/api/orders" ? Json("null") : CatalogAnswer(r)), TestContext.Current.CancellationToken);

        Assert.Empty(catalog.Orders);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requests_ThatGetNoResponse_AreRecordedAsStatusZeroWithTheErrorName(bool post)
    {
        var stats = new LoadStats();
        var api = ApiWith(_ => throw new HttpRequestException("boom"), stats);

        var (result, body) = post
            ? await api.PostAsync<object>("j", "POST /x", "x", new { }, TestContext.Current.CancellationToken)
            : await api.GetAsync<object>("j", "GET /x", "x", TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Status);
        Assert.Equal(nameof(HttpRequestException), result.Error);
        Assert.True(result.Failed);
        Assert.Null(body);
        Assert.Equal((1, 1), (stats.Total, stats.Failed));
    }

    [Fact]
    public async Task Requests_WithBadJson_AreRecordedAsNoResponse()
    {
        var stats = new LoadStats();
        var api = ApiWith(_ => Json("{ not json"), stats);

        var (get, _) = await api.GetAsync<List<Customer>>("j", "GET /x", "x", TestContext.Current.CancellationToken);
        var (post, _) = await api.PostAsync<List<Customer>>("j", "POST /x", "x", new { }, TestContext.Current.CancellationToken);

        Assert.Equal((0, "JsonException"), (get.Status, get.Error));
        Assert.Equal((0, "JsonException"), (post.Status, post.Error));
        Assert.Equal(2, stats.Failed);
    }

    [Fact]
    public async Task Requests_CancelledByTheCaller_Propagate()
    {
        using var cts = new CancellationTokenSource();
        var api = ApiWith(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        });

        await Assert.ThrowsAsync<TaskCanceledException>(() => api.GetAsync<object>("j", "GET /x", "x", cts.Token));
        await Assert.ThrowsAsync<TaskCanceledException>(() => api.PostAsync<object>("j", "POST /x", "x", new { }, cts.Token));
    }

    [Fact]
    public void Catalog_CreatedOrders_AreTakenOldestFirstAndCappedAtFiveHundred()
    {
        var catalog = new Catalog { Customers = [], Products = [], Orders = [] };
        var ids = Enumerable.Range(0, 502).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
        {
            catalog.AddCreated(id);
        }

        Assert.True(catalog.TryTakeCreated(out var first));
        Assert.Equal(ids[2], first);

        catalog.ReturnCreated(first);
        var taken = new List<Guid>();
        while (catalog.TryTakeCreated(out var id))
        {
            taken.Add(id);
        }

        Assert.Equal(500, taken.Count);
        Assert.Equal(ids[3], taken[0]);
        Assert.Equal(first, taken[^1]);
        Assert.False(catalog.TryTakeCreated(out _));
    }

    [Fact]
    public async Task Restock_PostsTheMissingQuantity_CountsSuccessesAndLogsFailures()
    {
        var ok = new Product(Guid.NewGuid(), "SKU-OK", "Kettle", 30);
        var low = new Product(Guid.NewGuid(), "SKU-LOW", "Lamp", 4);
        var broken = new Product(Guid.NewGuid(), "SKU-BAD", "Desk", 0);
        var bodies = new List<string>();
        var api = ApiWith(r =>
        {
            bodies.Add(r.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken).Result);
            return r.RequestUri!.AbsolutePath.Contains(low.Id.ToString(), StringComparison.Ordinal)
                ? Json("{}")
                : new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
        });
        var log = new List<string>();

        var restocked = await Restock.RunAsync(api, [ok, low, broken], log.Add, TestContext.Current.CancellationToken);

        Assert.Equal(1, restocked);
        Assert.Equal(["""{"quantity":96}""", """{"quantity":100}"""], bodies);
        Assert.Equal(["Could not restock SKU-BAD (status 500).", "Restocked 1 of 3 products to at least 100."], log);
    }

    [Fact]
    public async Task Restock_LogsTheErrorNameWhenThereWasNoResponse()
    {
        var api = ApiWith(_ => throw new HttpRequestException("boom"));
        var log = new List<string>();

        var restocked = await Restock.RunAsync(api, [new Product(Guid.NewGuid(), "SKU-BAD", "Desk", 0)], log.Add, TestContext.Current.CancellationToken);

        Assert.Equal(0, restocked);
        Assert.Equal("Could not restock SKU-BAD (status 0, HttpRequestException).", log[0]);
    }

    private sealed class FuncHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(string Method, string Journey)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request.Method.Method, string.Join(",", request.Headers.GetValues(OrdersApi.JourneyHeader))));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
    }
}
