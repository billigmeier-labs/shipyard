using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Orders.Console.Domain;
using Orders.Console.Integrations;
using Orders.Console.Integrations.GitHub;

namespace Orders.Console.Tests;

/// <summary>GitHubService against canned GitHub replies: requests it sends, parsing, caching and error handling.</summary>
public sealed class GitHubServiceTests
{
    private const string Repo = "/repos/billigmeier-labs/shipyard";
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 15, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ConsoleOptions Options = new() { Workflows = ["ci.yml"] };

    private sealed class Rig
    {
        public Rig(Func<HttpRequestMessage, HttpResponseMessage> reply)
        {
            Handler = new FakeHandler(reply);
            Http = new HttpClient(Handler);
            GitHubService.Configure(Http, Options);
            Service = new GitHubService(Http, Options, Time, NullLogger<GitHubService>.Instance);
        }

        public FakeHandler Handler { get; }

        public HttpClient Http { get; }

        public FakeTimeProvider Time { get; } = new(Now);

        public GitHubService Service { get; }

        public IEnumerable<string> Paths => Handler.Requests.Select(r => r.Method.Method + " " + r.RequestUri!.PathAndQuery);
    }

    /// <summary>Routes by path (query ignored); anything else is GitHub's 404.</summary>
    private static Rig Routed(Dictionary<string, string> routes, Func<HttpRequestMessage, HttpResponseMessage?>? first = null) =>
        new(r => first?.Invoke(r) ?? (routes.TryGetValue(r.Method.Method + " " + r.RequestUri!.AbsolutePath, out var json)
            ? FakeHandler.Json(json)
            : FakeHandler.Json("""{ "message": "Not Found" }""", HttpStatusCode.NotFound)));

    [Fact]
    public void Configure_sets_base_address_headers_and_a_token_when_there_is_one()
    {
        using var http = new HttpClient();
        GitHubService.Configure(http, new ConsoleOptions { GitHubApiUrl = "https://ghe.test/api/v3/", GitHubToken = "tok" });

        Assert.Equal("https://ghe.test/api/v3/", http.BaseAddress!.AbsoluteUri);
        Assert.Equal(TimeSpan.FromSeconds(20), http.Timeout);
        Assert.Equal("Bearer", http.DefaultRequestHeaders.Authorization!.Scheme);
        Assert.Equal("tok", http.DefaultRequestHeaders.Authorization.Parameter);
        Assert.Equal("2022-11-28", http.DefaultRequestHeaders.GetValues("X-GitHub-Api-Version").Single());
        Assert.Contains("application/vnd.github+json", http.DefaultRequestHeaders.Accept.Select(a => a.MediaType));
    }

    [Fact]
    public void Configure_sends_no_authorization_without_a_token()
    {
        using var http = new HttpClient();
        GitHubService.Configure(http, new ConsoleOptions { GitHubToken = null });

        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public void Name_and_interval_come_from_options()
    {
        var rig = new Rig(_ => FakeHandler.Json("{}"));

        Assert.Equal("github", rig.Service.Name);
        Assert.Equal(Options.GitHubPollInterval, rig.Service.Interval);
    }

    [Fact]
    public async Task CreateIssue_posts_the_issue_and_returns_its_number_and_url()
    {
        var rig = new Rig(_ => FakeHandler.Json("""{ "number": 42, "html_url": "https://github.com/x/y/issues/42" }""", HttpStatusCode.Created));

        var issue = await rig.Service.CreateIssueAsync(new NewIssue("Title", "Body", ["demo", "agent"]), Ct);

        Assert.Equal(new IssueRef(42, "https://github.com/x/y/issues/42"), issue);
        Assert.Equal($"POST {Repo}/issues", rig.Paths.Single());
        using var sent = JsonDocument.Parse(rig.Handler.Bodies.Single()!);
        Assert.Equal("Title", sent.RootElement.GetProperty("title").GetString());
        Assert.Equal(["demo", "agent"], sent.RootElement.GetProperty("labels").EnumerateArray().Select(l => l.GetString()));
    }

    [Fact]
    public async Task CloseIssue_patches_state_closed_as_not_planned()
    {
        var rig = new Rig(_ => FakeHandler.Json("{}"));

        await rig.Service.CloseIssueAsync(7, Ct);

        Assert.Equal($"PATCH {Repo}/issues/7", rig.Paths.Single());
        using var sent = JsonDocument.Parse(rig.Handler.Bodies.Single()!);
        Assert.Equal("closed", sent.RootElement.GetProperty("state").GetString());
        Assert.Equal("not_planned", sent.RootElement.GetProperty("state_reason").GetString());
    }

    [Fact]
    public async Task ClosePullRequest_and_comment_send_the_right_requests()
    {
        var rig = new Rig(_ => FakeHandler.Json("{}"));

        await rig.Service.ClosePullRequestAsync(9, Ct);
        await rig.Service.CommentOnPullRequestAsync(9, "hello", Ct);

        Assert.Equal([$"PATCH {Repo}/pulls/9", $"POST {Repo}/issues/9/comments"], rig.Paths);
        Assert.Contains("\"hello\"", rig.Handler.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenPullRequest_adds_labels_and_turns_on_auto_merge()
    {
        var rig = new Rig(r => FakeHandler.Json(r.RequestUri!.AbsolutePath.EndsWith("/pulls", StringComparison.Ordinal)
            ? """{ "number": 5, "node_id": "PR_node", "html_url": "https://github.com/x/y/pull/5" }"""
            : "{}"));

        var pr = await rig.Service.OpenPullRequestAsync(new NewPullRequest("branch", "main", "feat: x", "Closes #1", ["agent"]), Ct);

        Assert.Equal(new PullRequestRef(5, "https://github.com/x/y/pull/5"), pr);
        Assert.Equal([$"POST {Repo}/pulls", $"POST {Repo}/issues/5/labels", "POST /graphql"], rig.Paths);
        Assert.Contains("PR_node", rig.Handler.Bodies[2], StringComparison.Ordinal);
        Assert.Contains("enablePullRequestAutoMerge", rig.Handler.Bodies[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenPullRequest_without_labels_skips_the_label_call()
    {
        var rig = new Rig(r => FakeHandler.Json("""{ "number": 5, "node_id": "n", "html_url": "u" }"""));

        await rig.Service.OpenPullRequestAsync(new NewPullRequest("b", "main", "t", "body", []), Ct);

        Assert.DoesNotContain(rig.Paths, p => p.EndsWith("/labels", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task OpenPullRequest_still_returns_the_PR_when_auto_merge_fails(HttpStatusCode failure)
    {
        var rig = new Rig(r => r.RequestUri!.AbsolutePath == "/graphql"
            ? FakeHandler.Json("""{ "message": "denied" }""", failure)
            : FakeHandler.Json("""{ "number": 5, "node_id": "n", "html_url": "u" }"""));

        var pr = await rig.Service.OpenPullRequestAsync(new NewPullRequest("b", "main", "t", "body"), Ct);

        Assert.Equal(5, pr.Number);
    }

    [Fact]
    public async Task OpenPullRequest_still_returns_the_PR_when_graphql_reports_errors()
    {
        var rig = new Rig(r => r.RequestUri!.AbsolutePath == "/graphql"
            ? FakeHandler.Json("""{ "errors": [{ "message": "Auto merge is not allowed" }] }""")
            : FakeHandler.Json("""{ "number": 5, "node_id": "n", "html_url": "u" }"""));

        var pr = await rig.Service.OpenPullRequestAsync(new NewPullRequest("b", "main", "t", "body"), Ct);

        Assert.Equal(5, pr.Number);
    }

    [Fact]
    public async Task OpenPullRequest_does_not_swallow_a_cancelled_auto_merge()
    {
        var rig = new Rig(r => r.RequestUri!.AbsolutePath == "/graphql"
            ? throw new OperationCanceledException()
            : FakeHandler.Json("""{ "number": 5, "node_id": "n", "html_url": "u" }"""));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Service.OpenPullRequestAsync(new NewPullRequest("b", "main", "t", "body"), Ct));
    }

    [Fact]
    public async Task A_graphql_error_on_a_write_is_a_GitHubException_with_422_and_the_message()
    {
        var rig = new Rig(_ => FakeHandler.Json("""{ "errors": [{ "message": "Could not resolve" }] }"""));

        var ex = await Assert.ThrowsAsync<GitHubException>(() => rig.Service.GetReviewStateAsync(1, Ct));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, ex.Status);
        Assert.Equal("Could not resolve", ex.Message);
    }

    [Fact]
    public async Task A_graphql_error_without_a_message_uses_a_default()
    {
        var rig = new Rig(_ => FakeHandler.Json("""{ "errors": [{ "message": null }] }"""));

        var ex = await Assert.ThrowsAsync<GitHubException>(() => rig.Service.GetReviewStateAsync(1, Ct));

        Assert.Equal("GraphQL error", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{ "message": "Bad credentials" }""", "GitHub 401: Bad credentials")]
    [InlineData(HttpStatusCode.Forbidden, """{ "message": "API rate limit exceeded" }""", "GitHub 403: API rate limit exceeded")]
    [InlineData(HttpStatusCode.BadGateway, "<html>bad gateway</html>", "GitHub 502: <html>bad gateway</html>")]
    [InlineData(HttpStatusCode.InternalServerError, """{ "other": "x" }""", """GitHub 500: { "other": "x" }""")]
    [InlineData(HttpStatusCode.InternalServerError, """{ "message": null }""", """GitHub 500: { "message": null }""")]
    public async Task Error_replies_become_a_GitHubException_with_the_status_and_message(HttpStatusCode status, string body, string message)
    {
        var rig = new Rig(_ => FakeHandler.Json(body, status));

        var ex = await Assert.ThrowsAsync<GitHubException>(() => rig.Service.CloseIssueAsync(1, Ct));

        Assert.Equal(status, ex.Status);
        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public async Task An_empty_success_body_is_accepted_for_writes()
    {
        var rig = new Rig(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await rig.Service.CloseIssueAsync(1, Ct);

        Assert.Single(rig.Handler.Requests);
    }

    [Fact]
    public async Task Malformed_json_on_a_success_reply_throws_JsonException()
    {
        var rig = new Rig(_ => FakeHandler.Json("{ not json"));

        await Assert.ThrowsAnyAsync<JsonException>(() => rig.Service.GetActivityAsync(Ct));
    }

    [Fact]
    public async Task A_timeout_propagates_to_the_caller()
    {
        var rig = new Rig(_ => throw new TaskCanceledException("timed out"));

        await Assert.ThrowsAsync<TaskCanceledException>(() => rig.Service.ListAwaitingReviewAsync(Ct));
    }

    [Fact]
    public async Task GetActivity_counts_open_issues_by_label_and_lists_the_agents_pulls()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues"] = """
                [
                  { "number": 1, "labels": [{ "name": "agent" }, { "name": "risk:low" }] },
                  { "number": 2, "labels": [{ "name": "agent" }] },
                  { "number": 3, "labels": [{ "name": "bug" }], "pull_request": {} }
                ]
                """,
            [$"GET {Repo}/pulls"] = """
                [
                  { "number": 10, "title": "Open agent PR", "state": "open", "user": { "login": "claude[bot]" }, "html_url": "u10", "created_at": "2026-11-09T10:00:00Z", "merged_at": null },
                  { "number": 11, "title": "Merged agent PR", "state": "closed", "user": { "login": "claude[bot]" }, "html_url": "u11", "created_at": "2026-11-08T10:00:00Z", "merged_at": "2026-11-08T12:00:00Z" },
                  { "number": 12, "title": "Person PR", "state": "open", "user": { "login": "someone" }, "html_url": "u12", "created_at": "2026-11-07T10:00:00Z", "merged_at": null },
                  { "number": 13, "title": "Ghost PR", "state": "open", "user": null, "html_url": "u13", "created_at": "2026-11-07T10:00:00Z", "merged_at": null }
                ]
                """,
            [$"GET {Repo}/actions/workflows/ci.yml/runs"] = """
                { "workflow_runs": [{ "id": 77, "status": "completed", "conclusion": "success", "display_title": "CI run", "head_branch": "main",
                  "html_url": "run-url", "created_at": "2026-11-09T10:00:00Z", "run_started_at": "2026-11-09T10:00:00Z", "updated_at": "2026-11-09T10:05:00Z",
                  "head_sha": "abc", "event": "push" }] }
                """,
        });

        var activity = await rig.Service.GetActivityAsync(Ct);

        Assert.Equal(2, activity.OpenIssues);
        Assert.Equal([new LabelCount("agent", 2), new LabelCount("risk:low", 1)], activity.OpenIssuesByLabel);
        Assert.Equal([10, 11], activity.AgentPulls.Select(p => p.Number));
        Assert.Equal("merged", activity.AgentPulls[1].State);
        Assert.NotNull(activity.AgentPulls[1].MergedAt);
        Assert.Equal([10], activity.AgentPullsInFlight!.Select(p => p.Number));
        var run = Assert.Single(activity.LatestRuns);
        Assert.Equal(("ci", "success", "CI run", 77L, "abc", "push"), (run.Workflow, run.Conclusion, run.Title, run.Id, run.HeadSha, run.Event));
        Assert.Contains(rig.Paths, p => p.Contains("state=open&per_page=100", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetActivity_treats_a_missing_workflow_as_no_runs()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues"] = "[]",
            [$"GET {Repo}/pulls"] = "[]",
        });

        var activity = await rig.Service.GetActivityAsync(Ct);

        Assert.Empty(activity.LatestRuns);
    }

    [Fact]
    public async Task GetActivity_lets_other_errors_through()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues"] = "[]",
            [$"GET {Repo}/pulls"] = "[]",
        }, r => r.RequestUri!.AbsolutePath.Contains("/actions/", StringComparison.Ordinal)
            ? FakeHandler.Json("""{ "message": "boom" }""", HttpStatusCode.InternalServerError)
            : null);

        var ex = await Assert.ThrowsAsync<GitHubException>(() => rig.Service.GetActivityAsync(Ct));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.Status);
    }

    private static string IssueJson(int number, string title, string body = "", string? pull = null) => $$"""
        { "number": {{number}}, "title": "{{title}}", "state": "open", "html_url": "issue-{{number}}", "created_at": "2026-11-09T10:00:00Z",
          "user": { "login": "jbilligmeier" }, "labels": [{ "name": "agent" }]{{(pull is null ? "" : $", \"pull_request\": {pull}")}} }
        """;

    private static string PullJson(int number, string title, string body = "") => $$"""
        { "number": {{number}}, "title": "{{title}}", "body": "{{body}}", "state": "open", "html_url": "pull-{{number}}", "created_at": "2026-11-09T11:00:00Z",
          "merged_at": null, "user": { "login": "claude[bot]" } }
        """;

    [Fact]
    public async Task ListIssues_links_pulls_that_mention_the_issue_and_skips_pull_requests()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues"] = "[" + string.Join(",", IssueJson(1, "One"), IssueJson(2, "Two"), IssueJson(3, "PR as issue", pull: "{}")) + "]",
            [$"GET {Repo}/pulls"] = "[" + string.Join(",",
                PullJson(20, "feat: one", "Closes #1 and #1 again"),
                PullJson(21, "fix: other (#2)"),
                PullJson(22, "unrelated", "nothing")) + "]",
        });

        var issues = await rig.Service.ListIssuesAsync("agent", Ct);

        Assert.Equal([1, 2], issues.Select(i => i.Issue.Number));
        Assert.Equal([20], issues[0].Pulls.Select(p => p.Number));
        Assert.Equal([21], issues[1].Pulls.Select(p => p.Number));
        Assert.Equal("jbilligmeier", issues[0].Issue.Author);
        Assert.Equal(["agent"], issues[0].Issue.Labels);
        Assert.Contains(rig.Paths, p => p.Contains("state=open&labels=agent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListIssues_with_state_all_asks_for_all_and_keeps_six()
    {
        var issues = string.Join(",", Enumerable.Range(1, 8).Select(n => IssueJson(n, $"Issue {n}")));
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues"] = $"[{issues}]",
            [$"GET {Repo}/pulls"] = "[]",
        });

        var result = await rig.Service.ListIssuesAsync("needs human", Ct, "all");

        Assert.Equal(6, result.Count);
        Assert.Contains(rig.Paths, p => p.Contains("state=all&labels=needs%20human", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListIssues_with_an_unknown_state_asks_for_open()
    {
        var rig = Routed(new() { [$"GET {Repo}/issues"] = "[]", [$"GET {Repo}/pulls"] = "[]" });

        await rig.Service.ListIssuesAsync("x", Ct, "closed");

        Assert.Contains(rig.Paths, p => p.Contains("state=open&labels=x", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListAwaitingReview_keeps_ready_PRs_with_requested_reviewers_or_teams()
    {
        string P(int n, bool draft, string reviewers, string teams) => $$"""
            { "number": {{n}}, "title": "PR {{n}}", "state": "open", "html_url": "u", "created_at": "2026-11-09T11:00:00Z", "merged_at": null,
              "user": { "login": "a" }, "draft": {{(draft ? "true" : "false")}}, "requested_reviewers": [{{reviewers}}], "requested_teams": [{{teams}}] }
            """;
        var rig = Routed(new()
        {
            [$"GET {Repo}/pulls"] = "[" + string.Join(",",
                P(1, false, """{ "login": "josh" }""", ""),
                P(2, false, "", """{ "slug": "owners" }"""),
                P(3, true, """{ "login": "josh" }""", ""),
                P(4, false, "", "")) + "]",
        });

        var pulls = await rig.Service.ListAwaitingReviewAsync(Ct);

        Assert.Equal([1, 2], pulls.Select(p => p.Number));
    }

    private static Rig ReviewState(string decision, string files, Func<HttpRequestMessage, HttpResponseMessage?>? first = null)
    {
        var codeOwners = Convert.ToBase64String(Encoding.UTF8.GetBytes("# owners\n/infra/ @josh\n*.md @docs\n"));
        return Routed(new()
        {
            ["POST /graphql"] = $$"""{ "data": { "repository": { "pullRequest": { "reviewDecision": {{decision}}, "mergeStateStatus": "BLOCKED" } } } }""",
            [$"GET {Repo}/contents/.github/CODEOWNERS"] = $$"""{ "content": "{{codeOwners[..10]}}\n{{codeOwners[10..]}}" }""",
            [$"GET {Repo}/pulls/3/files"] = files,
        }, first);
    }

    [Fact]
    public async Task GetReviewState_reads_decision_merge_state_and_whether_codeowned_files_changed()
    {
        var rig = ReviewState("\"REVIEW_REQUIRED\"", """[{ "filename": "infra/main.tf" }, { "filename": "src/a.cs" }]""");

        var state = await rig.Service.GetReviewStateAsync(3, Ct);

        Assert.Equal(new PullReviewState(3, "REVIEW_REQUIRED", "BLOCKED", true), state);
        Assert.True(state.ReviewRequired);
        using var sent = JsonDocument.Parse(rig.Handler.Bodies[0]!);
        var variables = sent.RootElement.GetProperty("variables");
        Assert.Equal("billigmeier-labs", variables.GetProperty("owner").GetString());
        Assert.Equal("shipyard", variables.GetProperty("name").GetString());
        Assert.Equal(3, variables.GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task GetReviewState_with_no_owned_files_and_a_null_decision()
    {
        var rig = ReviewState("null", """[{ "filename": "src/a.cs" }]""");

        var state = await rig.Service.GetReviewStateAsync(3, Ct);

        Assert.Null(state.ReviewDecision);
        Assert.False(state.TouchesCodeOwned);
        Assert.False(state.ReviewRequired);
    }

    [Fact]
    public async Task GetReviewState_is_cached_for_15_seconds()
    {
        var rig = ReviewState("\"APPROVED\"", "[]");

        var first = await rig.Service.GetReviewStateAsync(3, Ct);
        var requestsAfterFirst = rig.Handler.Requests.Count;
        rig.Time.Advance(TimeSpan.FromSeconds(14));
        var cached = await rig.Service.GetReviewStateAsync(3, Ct);

        Assert.Same(first, cached);
        Assert.Equal(requestsAfterFirst, rig.Handler.Requests.Count);

        rig.Time.Advance(TimeSpan.FromSeconds(2));
        await rig.Service.GetReviewStateAsync(3, Ct);

        Assert.Equal(requestsAfterFirst * 2, rig.Handler.Requests.Count);
    }

    [Fact]
    public async Task GetReviewState_fails_when_CODEOWNERS_cannot_be_read()
    {
        var rig = ReviewState("null", "[]", r => r.RequestUri!.AbsolutePath.EndsWith("CODEOWNERS", StringComparison.Ordinal)
            ? FakeHandler.Json("""{ "message": "Not Found" }""", HttpStatusCode.NotFound)
            : null);

        var ex = await Assert.ThrowsAsync<GitHubException>(() => rig.Service.GetReviewStateAsync(3, Ct));

        Assert.Equal(HttpStatusCode.NotFound, ex.Status);
    }

    [Fact]
    public async Task GetReviewState_with_a_repository_without_a_slash_sends_an_empty_name()
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/graphql"
            ? FakeHandler.Json("""{ "data": { "repository": { "pullRequest": { "reviewDecision": null, "mergeStateStatus": null } } } }""")
            : r.RequestUri.AbsolutePath.EndsWith("CODEOWNERS", StringComparison.Ordinal)
                ? FakeHandler.Json($$"""{ "content": "{{Convert.ToBase64String("* @a"u8.ToArray())}}" }""")
                : FakeHandler.Json("[]"));
        var options = new ConsoleOptions { GitHubRepository = "solo" };
        using var http = new HttpClient(handler);
        GitHubService.Configure(http, options);
        var service = new GitHubService(http, options, new FakeTimeProvider(Now), NullLogger<GitHubService>.Instance);

        var state = await service.GetReviewStateAsync(1, Ct);

        Assert.Null(state.MergeState);
        using var sent = JsonDocument.Parse(handler.Bodies[0]!);
        Assert.Equal("", sent.RootElement.GetProperty("variables").GetProperty("name").GetString());
    }

    private static string Label(string name) => $$"""
        "label": { "name": "{{name}}" },
        """;

    private static string Assignee(string login) => $$"""
        "assignee": { "login": "{{login}}" },
        """;

    private static string Event(string kind, int issue, string created, bool pull = false, string? extra = null) => $$"""
        { "event": "{{kind}}", "created_at": "{{created}}", {{extra ?? ""}}
          "issue": { "number": {{issue}}, "html_url": "https://github.com/x/y/issues/{{issue}}"{{(pull ? ", \"pull_request\": {}" : "")}} } }
        """;

    [Fact]
    public async Task Poll_turns_GitHub_activity_into_events_since_the_cutoff()
    {
        var since = Now.AddHours(-2);
        var sha = "deadbeef";
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues/events"] = "[" + string.Join(",",
                Event("labeled", 1, "2026-11-09T14:30:00Z", extra: Label("agent")),
                Event("labeled", 2, "2026-11-09T10:00:00Z", extra: Label("old")),          // before the cutoff
                Event("assigned", 1, "2026-11-09T14:31:00Z", extra: Assignee("claude[bot]")),
                Event("assigned", 1, "2026-11-09T14:32:00Z", extra: "\"assignee\": null,"),                      // nobody assigned
                Event("labeled", 1, "2026-11-09T14:33:00Z"),                                                         // no label payload
                Event("closed", 1, "2026-11-09T14:34:00Z"),                                                          // not an event kind we show
                Event("labeled", 30, "2026-11-09T14:35:00Z", pull: true, extra: Label("needs-human")),
                Event("closed", 30, "2026-11-09T14:36:00Z", pull: true),                                             // PR events other than labeled are skipped
                """{ "event": "labeled", "created_at": "2026-11-09T14:37:00Z" }""",                                  // no issue
                """{ "event": "labeled", "created_at": "2026-11-09T14:38:00Z", "issue": null }""") + "]",
            [$"GET {Repo}/pulls"] = $$"""
                [
                  { "number": 30, "title": "feat: x", "body": "Closes #1", "state": "open", "html_url": "pull-30", "created_at": "2026-11-09T14:00:00Z", "merged_at": null,
                    "user": { "login": "claude[bot]" }, "base": { "ref": "main" }, "head": { "sha": "{{sha}}" } },
                  { "number": 29, "title": "fix: y", "state": "closed", "html_url": "pull-29", "created_at": "2026-11-09T13:00:00Z", "merged_at": "2026-11-09T13:30:00Z",
                    "user": { "login": "claude[bot]" }, "base": { "ref": "main" }, "head": { "sha": "old" } }
                ]
                """,
            [$"GET {Repo}/commits/{sha}/check-runs"] = """
                { "check_runs": [
                  { "name": "ci-ok", "status": "completed", "conclusion": "success", "completed_at": "2026-11-09T14:20:00Z", "html_url": "check-1" },
                  { "name": "Deploy preview", "status": "completed", "conclusion": "success", "completed_at": "2026-11-09T14:21:00Z", "html_url": "check-2" },
                  { "name": "Deploy preview 2", "status": "completed", "conclusion": "failure", "completed_at": "2026-11-09T14:22:00Z", "html_url": "check-3" },
                  { "name": "still running", "status": "in_progress", "conclusion": null, "completed_at": null, "html_url": "check-4" },
                  { "name": "stale", "status": "completed", "conclusion": "success", "completed_at": null, "html_url": "check-5" }
                ] }
                """,
            [$"GET {Repo}/actions/workflows/deploy.yml/runs"] = """
                { "workflow_runs": [
                  { "id": 501, "status": "completed", "conclusion": "success", "display_title": "chore: ship (#30)", "head_branch": "main", "html_url": "run-501",
                    "created_at": "2026-11-09T14:10:00Z", "run_started_at": "2026-11-09T14:10:00Z", "updated_at": "2026-11-09T14:30:00Z" },
                  { "id": 400, "status": "completed", "conclusion": "success", "display_title": "old", "head_branch": "main", "html_url": "run-400",
                    "created_at": "2026-11-01T14:10:00Z", "run_started_at": "2026-11-01T14:10:00Z", "updated_at": "2026-11-01T14:30:00Z" }
                ] }
                """,
            [$"GET {Repo}/actions/runs/501/jobs"] = """
                { "jobs": [
                  { "id": 1, "name": "Staging / Deploy", "status": "completed", "conclusion": "success", "started_at": "2026-11-09T14:11:00Z", "completed_at": "2026-11-09T14:15:00Z" },
                  { "id": 2, "name": "Production / Deploy", "status": "in_progress", "conclusion": null, "started_at": "2026-11-09T14:16:00Z", "completed_at": null }
                ] }
                """,
        }, r => r.RequestUri!.AbsolutePath == $"{Repo}/issues" ? FakeHandler.Json(
            "[" + IssueJson(1, "First issue").Replace("2026-11-09T10:00:00Z", "2026-11-09T14:40:00Z") + "," + IssueJson(2, "Old issue").Replace("2026-11-09T10:00:00Z", "2026-11-01T10:00:00Z") + "," + IssueJson(30, "A PR", pull: "{}") + "]") : null);

        var events = await rig.Service.PollAsync(since, Ct);

        string Line(ConsoleEvent e) => $"{e.Kind}|{e.Subject}|{e.Detail}|{e.Url}";
        var lines = events.Select(Line).ToList();
        Assert.Contains("issue.labeled|issue#1|agent|https://github.com/x/y/issues/1", lines);
        Assert.Contains("issue.assigned|issue#1|claude[bot]|https://github.com/x/y/issues/1", lines);
        Assert.Contains("issue.labeled|pr#30|needs-human|https://github.com/x/y/issues/30", lines);
        Assert.DoesNotContain(lines, l => l.Contains("|old|", StringComparison.Ordinal));
        Assert.Equal(1, events.Count(e => e.Kind == EventKinds.IssueAssigned));
        Assert.Contains("issue.opened|issue#1|jbilligmeier: First issue|issue-1", lines);
        Assert.DoesNotContain(lines, l => l.Contains("Old issue", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("A PR", StringComparison.Ordinal) && l.StartsWith("issue.opened", StringComparison.Ordinal));
        Assert.Contains("pr.opened|pr#30|claude[bot]: feat: x (refs #1)|pull-30", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("pr.merged", StringComparison.Ordinal) && l.Contains("pr#30", StringComparison.Ordinal));
        Assert.Contains("pr.merged|pr#29|merged into main|pull-29", lines);
        Assert.Contains("pr.opened|pr#29|claude[bot]: fix: y|pull-29", lines);
        Assert.Contains("check.completed|pr#30|ci-ok: success|check-1", lines);
        Assert.Contains("check.completed|pr#30|Deploy preview: success|check-2", lines);
        Assert.Contains("check.completed|pr#30|Deploy preview 2: failure|check-3", lines);
        Assert.Contains("preview.up|pr#30|pr-30.demo.joshb.app|https://pr-30.demo.joshb.app", lines);
        Assert.Equal(1, events.Count(e => e.Kind == EventKinds.PreviewUp));
        Assert.DoesNotContain(lines, l => l.Contains("still running", StringComparison.Ordinal) || l.Contains("stale", StringComparison.Ordinal));
        Assert.Contains("deploy.started|staging|main: chore: ship (#30)|run-501", lines);
        Assert.Contains("deploy.succeeded|staging|main: chore: ship (#30)|run-501", lines);
        Assert.Contains("deploy.started|prod|main: chore: ship (#30)|run-501", lines);
        Assert.DoesNotContain("deploy.succeeded|prod|main: chore: ship (#30)|run-501", lines);
        Assert.DoesNotContain(lines, l => l.Contains("run-400", StringComparison.Ordinal));
        Assert.All(events, e => Assert.True(e.At >= since));
        // A merged PR's head commit is not polled for checks; only open ones.
        Assert.DoesNotContain(rig.Paths, p => p.Contains("/commits/old/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Poll_without_a_deploy_workflow_or_jobs_adds_no_deploy_events()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues/events"] = "[]",
            [$"GET {Repo}/pulls"] = "[]",
            [$"GET {Repo}/actions/workflows/deploy.yml/runs"] = """
                { "workflow_runs": [{ "id": 9, "status": "completed", "conclusion": "failure", "display_title": "t", "head_branch": "main", "html_url": "r",
                  "created_at": "2026-11-09T14:10:00Z", "updated_at": "2026-11-09T14:30:00Z" }] }
                """,
        }, r => r.RequestUri!.AbsolutePath == $"{Repo}/issues" ? FakeHandler.Json("[]") : null);

        // The run's jobs can't be read (404), so there is nothing to report for it.
        var events = await rig.Service.PollAsync(Now.AddDays(-1), Ct);

        Assert.Empty(events);
    }

    [Fact]
    public async Task Poll_with_a_run_without_started_jobs_reports_nothing()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues/events"] = "[]",
            [$"GET {Repo}/pulls"] = "[]",
            [$"GET {Repo}/actions/workflows/deploy.yml/runs"] = """
                { "workflow_runs": [{ "id": 9, "status": "completed", "conclusion": "skipped", "display_title": "t", "head_branch": "main", "html_url": "r",
                  "created_at": "2026-11-09T14:10:00Z", "updated_at": "2026-11-09T14:30:00Z" }] }
                """,
            [$"GET {Repo}/actions/runs/9/jobs"] = """{ "jobs": [{ "id": 1, "name": "Staging / Deploy", "status": "completed", "conclusion": "skipped" }] }""",
        }, r => r.RequestUri!.AbsolutePath == $"{Repo}/issues" ? FakeHandler.Json("[]") : null);

        var events = await rig.Service.PollAsync(Now.AddDays(-1), Ct);

        Assert.Empty(events);
    }

    [Fact]
    public async Task Poll_propagates_a_server_error()
    {
        var rig = new Rig(_ => FakeHandler.Text("down", HttpStatusCode.ServiceUnavailable));

        var ex = await Assert.ThrowsAsync<GitHubException>(() => rig.Service.PollAsync(Now, Ct));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.Status);
        Assert.Equal("GitHub 503: down", ex.Message);
    }

    [Fact]
    public async Task Poll_reads_each_job_list_once_for_completed_runs()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/issues/events"] = "[]",
            [$"GET {Repo}/pulls"] = "[]",
            [$"GET {Repo}/actions/workflows/deploy.yml/runs"] = """
                { "workflow_runs": [{ "id": 9, "status": "completed", "conclusion": "success", "display_title": "t", "head_branch": "main", "html_url": "r",
                  "created_at": "2026-11-09T14:10:00Z", "updated_at": "2026-11-09T14:30:00Z" }] }
                """,
            [$"GET {Repo}/actions/runs/9/jobs"] = """{ "jobs": [{ "id": 1, "name": "Production / Deploy", "status": "completed", "conclusion": "success", "started_at": "2026-11-09T14:11:00Z", "completed_at": "2026-11-09T14:15:00Z" }] }""",
        }, r => r.RequestUri!.AbsolutePath == $"{Repo}/issues" ? FakeHandler.Json("[]") : null);

        var first = await rig.Service.PollAsync(Now.AddDays(-1), Ct);
        var second = await rig.Service.PollAsync(Now.AddDays(-1), Ct);

        Assert.Equal(first.Count, second.Count);
        Assert.Equal(1, rig.Paths.Count(p => p.Contains("/actions/runs/9/jobs", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Delivery_stats_are_cached_and_what_was_read_about_finished_runs_and_merged_PRs_is_kept()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/actions/workflows/ci.yml/runs"] = """
                { "workflow_runs": [{ "status": "completed", "conclusion": "success", "display_title": "no id", "head_branch": "x", "html_url": "r",
                  "created_at": "2026-11-09T14:00:00Z", "updated_at": "2026-11-09T14:10:00Z", "event": "pull_request" }] }
                """,
            [$"GET {Repo}/pulls"] = """
                [{ "number": 5, "title": "feat", "state": "closed", "user": { "login": "claude[bot]" }, "created_at": "2026-11-09T10:00:00Z", "merged_at": "2026-11-09T11:00:00Z",
                   "labels": [] }]
                """,
            [$"GET {Repo}/pulls/5/reviews"] = "[]",
            [$"GET {Repo}/pulls/5"] = """{ "additions": 10, "deletions": 5 }""",
            [$"GET {Repo}/issues/5/timeline"] = "[]",
            [$"GET {Repo}/actions/workflows/deploy.yml/runs"] = """
                { "workflow_runs": [{ "id": 600, "status": "completed", "conclusion": "failure", "display_title": "deploy", "head_branch": "main", "html_url": "r600",
                  "created_at": "2026-11-09T12:00:00Z", "updated_at": "2026-11-09T12:10:00Z" }] }
                """,
            [$"GET {Repo}/issues"] = """[{ "number": 8, "labels": [] }, { "number": 9, "labels": [], "pull_request": {} }]""",
            [$"GET {Repo}/actions/workflows/mutation.yml/runs"] = """
                { "workflow_runs": [{ "id": 700, "status": "completed", "conclusion": "success", "display_title": "nightly", "head_branch": "main", "html_url": "r700",
                  "created_at": "2026-11-09T02:00:00Z", "updated_at": "2026-11-09T02:30:00Z" }] }
                """,
            [$"GET {Repo}/actions/runs/700/jobs"] = """{ "jobs": [{ "id": 71, "name": "mutation", "status": "completed", "conclusion": "success" }] }""",
            [$"GET {Repo}/check-runs/71/annotations"] = """
                [{ "title": "other", "message": "1" }, { "title": "mutation-score", "message": " 72.5% " }, { "title": "mutation-score", "message": "n/a" }, { "title": "mutation-score" }]
                """,
            // GitHub cannot say what the failed deploy's jobs were, so it is not counted as a rollback.
        });

        var stats = await rig.Service.GetDeliveryStatsAsync(Ct);
        var requests = rig.Handler.Requests.Count;
        var again = await rig.Service.GetDeliveryStatsAsync(Ct);

        Assert.Same(stats, again);
        Assert.Equal(requests, rig.Handler.Requests.Count);
        Assert.Equal(72.5, stats.MutationScore);
        Assert.Equal(1, stats.FlakyTests);
        Assert.Equal([15], stats.PullSizes);
        Assert.Equal(0, stats.ProdRollbacks);

        rig.Time.Advance(TimeSpan.FromMinutes(6));
        var refreshed = await rig.Service.GetDeliveryStatsAsync(Ct);

        Assert.NotSame(stats, refreshed);
        Assert.Equal(72.5, refreshed.MutationScore);
        Assert.Equal(1, rig.Paths.Count(p => p.Contains("/check-runs/71/annotations", StringComparison.Ordinal)));
        Assert.Equal(1, rig.Paths.Count(p => p.EndsWith($"{Repo}/pulls/5", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Delivery_stats_treat_an_unreadable_issue_count_and_pull_detail_as_missing()
    {
        var rig = Routed(new()
        {
            [$"GET {Repo}/pulls"] = """
                [{ "number": 5, "title": "feat", "state": "closed", "user": { "login": "someone" }, "created_at": "2026-11-09T10:00:00Z", "merged_at": "2026-11-09T11:00:00Z" }]
                """,
        }, r => r.RequestUri!.AbsolutePath.EndsWith("/issues", StringComparison.Ordinal)
            ? FakeHandler.Json("""{ "message": "rate limited" }""", HttpStatusCode.Forbidden)
            : null);

        var stats = await rig.Service.GetDeliveryStatsAsync(Ct);

        Assert.Null(stats.FlakyTests);
        Assert.Null(stats.MutationScore);
        Assert.Empty(stats.PullSizes);
    }

    [Fact]
    public void Timeline_Facts_ignores_events_without_the_fields_it_needs()
    {
        using var doc = JsonDocument.Parse("""
            [
              { "event": "reviewed", "state": "approved", "submitted_at": "2026-11-09T12:00:00Z", "user": { "login": "josh", "type": "User" } },
              { "event": "reviewed", "state": "approved", "submitted_at": "2026-11-09T12:30:00Z", "user": { "login": "claude[bot]" } },
              { "event": "reviewed", "state": "dismissed", "submitted_at": "2026-11-09T12:40:00Z", "user": { "login": "josh", "type": "User" } },
              { "event": "reviewed", "state": "approved", "submitted_at": "2026-11-09T12:50:00Z", "user": null },
              { "state": "approved", "created_at": "2026-11-09T12:55:00Z" },
              { "event": "added_to_merge_queue", "created_at": "2026-11-09T13:00:00Z" }
            ]
            """);

        var facts = Timeline.Facts(doc.RootElement.EnumerateArray().ToList(), Now.AddHours(-5), Now.AddHours(-1), "claude[bot]");

        Assert.NotNull(facts);
    }
}
