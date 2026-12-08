using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Orders.Console.Tests;

/// <summary>Partials rendered on their own with a model no page passes them today (the pages only ever give them known ids).</summary>
public sealed class PartialRenderingTests : IDisposable
{
    private readonly PageFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<string> RenderAsync<TModel>(string path, TModel model)
    {
        using var scope = _factory.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var found = scope.ServiceProvider.GetRequiredService<IRazorViewEngine>().GetView(null, path, false);
        Assert.True(found.Success, $"{path} was not found.");

        var viewData = new ViewDataDictionary<TModel>(new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), new ModelStateDictionary()) { Model = model };
        var tempData = scope.ServiceProvider.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(http);
        using var writer = new StringWriter();
        var context = new ViewContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), found.View, viewData, tempData, writer, new HtmlHelperOptions());

        await found.View.RenderAsync(context);
        return writer.ToString();
    }

    [Fact]
    public async Task An_explain_link_for_an_unknown_topic_is_plain_text()
    {
        var html = await RenderAsync("/Pages/Shared/_Explain.cshtml", ("no-such-topic", "What is this?"));

        Assert.Equal("<span>What is this?</span>", html.Trim());
    }

    [Fact]
    public async Task An_explain_link_for_a_known_topic_opens_its_drawer()
    {
        var html = await RenderAsync("/Pages/Shared/_Explain.cshtml", ("ecs", "Where do these run?"));

        Assert.Contains("data-explain=\"ecs\"", html, StringComparison.Ordinal);
        Assert.Contains("<span>Where do these run?</span>", html, StringComparison.Ordinal);
    }
}
