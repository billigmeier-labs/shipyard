using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Orders.Console.Integrations.GitHub;

namespace Orders.Console.Tests;

public sealed class ETagCacheHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpResponseMessage WithETag(string body, string etag, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = FakeHandler.Json(body, status);
        response.Headers.ETag = new EntityTagHeaderValue(etag);
        return response;
    }

    private static HttpClient Client(FakeHandler inner, ETagCache? cache = null) =>
        new(new ETagCacheHandler(cache ?? new ETagCache()) { InnerHandler = inner }) { BaseAddress = new Uri("https://api.example/") };

    [Fact]
    public async Task A_304_comes_back_as_the_cached_200_and_sends_If_None_Match()
    {
        var inner = new FakeHandler(r => r.Headers.IfNoneMatch.Count == 0
            ? WithETag("""{"n":1}""", "\"v1\"")
            : new HttpResponseMessage(HttpStatusCode.NotModified));
        using var http = Client(inner);

        var first = await http.GetAsync("things", Ct);
        var second = await http.GetAsync("things", Ct);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("""{"n":1}""", await second.Content.ReadAsStringAsync(Ct));
        Assert.Equal("application/json", second.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""{"n":1}""", await first.Content.ReadAsStringAsync(Ct));
        Assert.Empty(inner.Requests[0].Headers.IfNoneMatch);
        Assert.Equal("\"v1\"", inner.Requests[1].Headers.IfNoneMatch.Single().ToString());
    }

    [Fact]
    public async Task A_new_200_replaces_the_cached_body_and_etag()
    {
        var version = 1;
        var inner = new FakeHandler(_ => WithETag($$"""{"n":{{version}}}""", $"\"v{version}\""));
        using var http = Client(inner);

        await http.GetAsync("things", Ct);
        version = 2;
        var changed = await http.GetAsync("things", Ct);
        await http.GetAsync("things", Ct);

        Assert.Equal("""{"n":2}""", await changed.Content.ReadAsStringAsync(Ct));
        Assert.Equal("\"v1\"", inner.Requests[1].Headers.IfNoneMatch.Single().ToString());
        Assert.Equal("\"v2\"", inner.Requests[2].Headers.IfNoneMatch.Single().ToString());
    }

    [Fact]
    public async Task Different_urls_are_cached_separately()
    {
        var inner = new FakeHandler(r => WithETag($"\"{r.RequestUri!.PathAndQuery}\"", "\"x\""));
        using var http = Client(inner);

        await http.GetAsync("a?page=1", Ct);
        await http.GetAsync("a?page=2", Ct);

        Assert.Empty(inner.Requests[1].Headers.IfNoneMatch);
    }

    [Fact]
    public async Task A_304_with_nothing_cached_is_passed_through()
    {
        var inner = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        using var http = Client(inner);

        var response = await http.GetAsync("things", Ct);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
    }

    [Fact]
    public async Task Errors_and_replies_without_an_etag_are_not_cached()
    {
        var inner = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/fail"
            ? WithETag("""{"message":"boom"}""", "\"bad\"", HttpStatusCode.InternalServerError)
            : FakeHandler.Json("{}"));
        using var http = Client(inner);

        var failed = await http.GetAsync("fail", Ct);
        await http.GetAsync("fail", Ct);
        await http.GetAsync("plain", Ct);
        await http.GetAsync("plain", Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.All(inner.Requests, r => Assert.Empty(r.Headers.IfNoneMatch));
    }

    [Fact]
    public async Task Only_GETs_are_cached()
    {
        var inner = new FakeHandler(_ => WithETag("{}", "\"p\""));
        using var http = Client(inner);

        await http.PostAsync("things", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        await http.PostAsync("things", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        await http.GetAsync("things", Ct);

        Assert.All(inner.Requests, r => Assert.Empty(r.Headers.IfNoneMatch));
    }

    [Fact]
    public async Task The_cache_is_shared_through_the_store_and_a_reply_without_a_content_type_still_works()
    {
        var cache = new ETagCache();
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("raw"u8.ToArray()) };
        response.Content.Headers.ContentType = null;
        response.Headers.ETag = new EntityTagHeaderValue("\"raw\"");
        using (var first = Client(new FakeHandler(_ => response), cache))
        {
            await first.GetAsync("blob", Ct);
        }

        var inner = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        using var second = Client(inner, cache);
        var replay = await second.GetAsync("blob", Ct);

        Assert.Equal("raw", await replay.Content.ReadAsStringAsync(Ct));
        Assert.Null(replay.Content.Headers.ContentType);
        Assert.Equal("\"raw\"", inner.Requests.Single().Headers.IfNoneMatch.Single().ToString());
    }

    [Fact]
    public async Task The_cache_is_emptied_when_it_reaches_500_entries()
    {
        var cache = new ETagCache();
        var inner = new FakeHandler(r => WithETag("{}", "\"e\""));
        using var http = Client(inner, cache);

        for (var i = 0; i < 500; i++)
        {
            await http.GetAsync($"item/{i}", Ct);
        }

        Assert.Equal(500, cache.Entries.Count);

        await http.GetAsync("item/500", Ct);

        Assert.Single(cache.Entries);
        Assert.True(cache.Entries.ContainsKey("https://api.example/item/500"));
    }
}
