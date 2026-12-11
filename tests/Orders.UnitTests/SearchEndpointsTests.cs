using System.Reflection;
using Microsoft.AspNetCore.Http.HttpResults;
using Orders.Api.Features.Search;

namespace Orders.UnitTests;

public class SearchEndpointsTests
{
    /// <summary>
    /// Model validation (<c>[Required]</c>) answers a blank <c>q</c> over HTTP before the handler runs, so the handler's
    /// own check is only reachable by calling it directly. It must answer before touching the database or flags.
    /// </summary>
    [Fact]
    public async Task Search_BlankQuery_ReturnsTheQRequiredProblemWithoutUsingAnyService()
    {
        var search = typeof(SearchEndpoints).GetMethod("Search", BindingFlags.NonPublic | BindingFlags.Static)!;

        var task = (Task)search.Invoke(null, ["  \t ", null, null, null, TestContext.Current.CancellationToken])!;
        await task;
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var problem = (ValidationProblem)result.GetType().GetProperty("Result")!.GetValue(result)!;

        var error = Assert.Single(problem.ProblemDetails.Errors);
        Assert.Equal("q", error.Key);
        Assert.Equal(["The q field is required."], error.Value);
    }
}
