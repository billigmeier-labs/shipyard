using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orders.Console.Integrations.Aws;

namespace Orders.Console.Tests;

public sealed class AwsDemoRunsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 30, 0, TimeSpan.Zero);

    private readonly IAmazonSimpleSystemsManagement _ssm = Substitute.For<IAmazonSimpleSystemsManagement>();
    private readonly IAmazonS3 _s3 = Substitute.For<IAmazonS3>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private AwsDemoRuns Sut(string? bucket = null) => new(_ssm, _s3, new ConsoleOptions { MetricsBucket = bucket }, _time);

    private void Parameter(string name, string? value) =>
        _ssm.GetParameterAsync(Arg.Is<GetParameterRequest>(r => r.Name == name), Arg.Any<CancellationToken>())
            .Returns(new GetParameterResponse { Parameter = value is null ? null : new Parameter { Value = value } });

    private void StoredObject(string bucket, string key, string body) =>
        _s3.GetObjectAsync(bucket, key, Arg.Any<CancellationToken>())
            .Returns(new GetObjectResponse { ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes(body)) });

    [Fact]
    public void Key_is_under_the_runs_prefix() => Assert.Equal("runs/12.json", AwsDemoRuns.Key("12"));

    [Fact]
    public async Task Current_run_is_trimmed_and_cached_for_a_minute()
    {
        Parameter("/shipyard/demo-run", " 7\n");
        var sut = Sut();

        Assert.Equal("7", await sut.GetCurrentRunAsync(_ct));
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal("7", await sut.GetCurrentRunAsync(_ct));
        await _ssm.Received(1).GetParameterAsync(Arg.Any<GetParameterRequest>(), Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromSeconds(2));
        Parameter("/shipyard/demo-run", "8");
        Assert.Equal("8", await sut.GetCurrentRunAsync(_ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Current_run_is_null_when_the_parameter_is_blank_or_has_no_value(string? value)
    {
        Parameter("/shipyard/demo-run", value);
        Assert.Null(await Sut().GetCurrentRunAsync(_ct));
    }

    [Fact]
    public async Task Current_run_is_null_when_the_parameter_does_not_exist()
    {
        _ssm.GetParameterAsync(Arg.Any<GetParameterRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new ParameterNotFoundException("missing"));
        Assert.Null(await Sut().GetCurrentRunAsync(_ct));
    }

    [Fact]
    public async Task Current_run_propagates_other_sdk_errors()
    {
        _ssm.GetParameterAsync(Arg.Any<GetParameterRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonSimpleSystemsManagementException("denied"));
        await Assert.ThrowsAsync<AmazonSimpleSystemsManagementException>(() => Sut().GetCurrentRunAsync(_ct));
    }

    [Fact]
    public async Task Save_writes_json_to_the_configured_bucket_and_returns_links()
    {
        PutObjectRequest? put = null;
        _s3.PutObjectAsync(Arg.Do<PutObjectRequest>(r => put = r), Arg.Any<CancellationToken>()).Returns(new PutObjectResponse());

        var saved = await Sut("my-bucket").SaveAsync("5", "{\"a\":1}", _ct);

        Assert.NotNull(put);
        Assert.Equal(("my-bucket", "runs/5.json", "{\"a\":1}", "application/json"), (put.BucketName, put.Key, put.ContentBody, put.ContentType));
        Assert.Equal("s3://my-bucket/runs/5.json", saved.Location);
        Assert.Equal("https://us-east-1.console.aws.amazon.com/s3/object/my-bucket?region=us-east-1&prefix=runs%2F5.json", saved.Url);
        await _ssm.DidNotReceive().GetParameterAsync(Arg.Any<GetParameterRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Bucket_comes_from_ssm_once_when_not_configured()
    {
        Parameter("/shipyard/metrics-bucket", "ssm-bucket");
        var sut = Sut();

        var first = await sut.SaveAsync("1", "{}", _ct);
        await sut.SaveAsync("2", "{}", _ct);

        Assert.Equal("s3://ssm-bucket/runs/1.json", first.Location);
        await _ssm.Received(1).GetParameterAsync(Arg.Any<GetParameterRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Missing_bucket_is_an_error_naming_the_parameter()
    {
        Parameter("/shipyard/metrics-bucket", null);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Sut().SaveAsync("1", "{}", _ct));
        Assert.Contains("/shipyard/metrics-bucket", ex.Message);
        await _s3.DidNotReceive().PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Save_propagates_s3_errors()
    {
        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonS3Exception("denied"));
        await Assert.ThrowsAsync<AmazonS3Exception>(() => Sut("b").SaveAsync("1", "{}", _ct));
    }

    [Fact]
    public async Task List_reads_every_page_keeps_json_newest_first_up_to_twelve_and_caches()
    {
        var old = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var objects = Enumerable.Range(1, 13).Select(i => new S3Object { Key = $"runs/{i}.json", LastModified = old.AddDays(i) }).ToList();
        objects.Add(new S3Object { Key = "runs/readme.txt", LastModified = old.AddDays(30) });
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>()).Returns(
            new ListObjectsV2Response { S3Objects = objects.Take(6).ToList(), IsTruncated = true, NextContinuationToken = "c2" },
            new ListObjectsV2Response { S3Objects = objects.Skip(6).ToList(), IsTruncated = false, NextContinuationToken = "ignored" });
        foreach (var o in objects)
        {
            StoredObject("b", o.Key, $"json of {o.Key}");
        }

        var sut = Sut("b");
        var files = await sut.ListAsync(_ct);

        Assert.Equal(12, files.Count);
        Assert.Equal("13", files[0].Run);
        Assert.Equal("json of runs/13.json", files[0].Json);
        Assert.Equal(new DateTimeOffset(old.AddDays(13)), files[0].SavedAt);
        Assert.Equal("2", files[^1].Run);
        Assert.DoesNotContain(files, f => f.Run == "readme");
        await _s3.Received(1).ListObjectsV2Async(Arg.Is<ListObjectsV2Request>(r => r.ContinuationToken == "c2" && r.Prefix == "runs/" && r.BucketName == "b"), Arg.Any<CancellationToken>());

        Assert.Same(files, await sut.ListAsync(_ct));
        await _s3.Received(2).ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_uses_now_for_objects_without_a_timestamp_and_is_empty_for_a_missing_page()
    {
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>()).Returns(
            new ListObjectsV2Response { S3Objects = [new S3Object { Key = "runs/9.json", LastModified = null }], IsTruncated = null },
            new ListObjectsV2Response { S3Objects = null });
        StoredObject("b", "runs/9.json", "{}");
        var sut = Sut("b");

        var file = Assert.Single(await sut.ListAsync(_ct));
        Assert.Equal(("9", Now), (file.Run, file.SavedAt));

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(await sut.ListAsync(_ct));
    }

    [Fact]
    public async Task Saving_clears_the_list_cache()
    {
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>()).Returns(new ListObjectsV2Response { S3Objects = [] });
        _s3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>()).Returns(new PutObjectResponse());
        var sut = Sut("b");

        await sut.ListAsync(_ct);
        await sut.SaveAsync("3", "{}", _ct);
        await sut.ListAsync(_ct);

        await _s3.Received(2).ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task List_propagates_s3_errors()
    {
        _s3.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>()).ThrowsAsync(new AmazonS3Exception("denied"));
        await Assert.ThrowsAsync<AmazonS3Exception>(() => Sut("b").ListAsync(_ct));
    }
}
