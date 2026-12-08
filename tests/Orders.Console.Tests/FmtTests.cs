using Orders.Console.Integrations;
using Orders.Console.Pages;
using Orders.Console.Scenarios;

namespace Orders.Console.Tests;

public sealed class FmtTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 8, 15, 0, 0, TimeSpan.Zero);

    private static string Html(Microsoft.AspNetCore.Html.IHtmlContent content)
    {
        using var writer = new StringWriter();
        content.WriteTo(writer, System.Text.Encodings.Web.HtmlEncoder.Default);
        return writer.ToString();
    }

    [Fact]
    public void A_time_is_a_twelve_hour_UTC_time_element_and_missing_times_are_blank()
    {
        var html = Html(Fmt.Time(new DateTimeOffset(2026, 11, 8, 15, 7, 0, TimeSpan.FromHours(2))));

        Assert.Contains("datetime=\"2026-11-08T13:07:00", html, StringComparison.Ordinal);
        Assert.Contains(">1:07 PM UTC</time>", html, StringComparison.Ordinal);
        Assert.Equal("", Html(Fmt.Time(null)));
        Assert.Equal("", Html(Fmt.Time(DateTimeOffset.MinValue)));
    }

    [Theory]
    [InlineData(-5, "just now")]
    [InlineData(0, "0 s ago")]
    [InlineData(59, "59 s ago")]
    [InlineData(60, "1 min ago")]
    [InlineData(3599, "59 min ago")]
    [InlineData(3600, "1 h ago")]
    [InlineData(86_399, "23 h ago")]
    [InlineData(86_400, "1 d ago")]
    [InlineData(259_200, "3 d ago")]
    public void Ago_uses_the_largest_whole_unit(int secondsAgo, string expected) =>
        Assert.Equal(expected, Fmt.Ago(Now.AddSeconds(-secondsAgo), Now));

    [Theory]
    [InlineData(-3, "0 s")]
    [InlineData(0, "0 s")]
    [InlineData(95, "95 s")]
    public void Seconds_never_goes_negative(int seconds, string expected) =>
        Assert.Equal(expected, Fmt.Seconds(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData(0.0, "0/min")]
    [InlineData(2.5, "2.5/min")]
    [InlineData(9.96, "10/min")]
    [InlineData(1234.4, "1,234/min")]
    public void Rate_keeps_a_decimal_only_when_it_is_small(double perMinute, string expected) =>
        Assert.Equal(expected, Fmt.Rate(perMinute));

    [Theory]
    [InlineData(0.0, "0%")]
    [InlineData(0.004, "0.4%")]
    [InlineData(0.05, "5.0%")]
    [InlineData(0.25, "25%")]
    [InlineData(0.256, "25.6%")]
    [InlineData(1.0, "100%")]
    public void Percent_shows_small_shares_with_a_decimal(double share, string expected) =>
        Assert.Equal(expected, Fmt.Percent(share));

    [Fact]
    public void Latency_reads_in_milliseconds_below_a_second_and_seconds_above()
    {
        Assert.Equal("n/a", Fmt.Ms(null));
        Assert.Equal("380 ms", Fmt.Ms(TimeSpan.FromMilliseconds(380)));
        Assert.Equal("2.1 s", Fmt.Ms(TimeSpan.FromMilliseconds(2100)));
    }

    [Fact]
    public void A_sparkline_draws_a_bar_per_minute_and_marks_the_error_share()
    {
        var minutes = new List<TrafficPoint>
        {
            new(Now, 0, 0, null),
            new(Now.AddMinutes(1), 10, 0, null),
            new(Now.AddMinutes(2), 20, 5, null),
        };

        var html = Html(Fmt.Sparkline(minutes, "prod \"requests\""));

        Assert.Contains("aria-label=\"prod &quot;requests&quot;\"", html, StringComparison.Ordinal);
        Assert.Equal(3, CountOf(html, "class=\"spark-bar\""));
        Assert.Equal(1, CountOf(html, "class=\"spark-err\""));
    }

    [Fact]
    public void A_sparkline_without_data_is_an_empty_chart()
    {
        var html = Html(Fmt.Sparkline([], "nothing"));

        Assert.StartsWith("<svg", html, StringComparison.Ordinal);
        Assert.DoesNotContain("spark-bar", html, StringComparison.Ordinal);
        Assert.EndsWith("</svg>", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "met", "pill-ok")]
    [InlineData(false, "missed", "pill-bad")]
    [InlineData(null, "no data", "pill-muted")]
    public void A_verdict_has_text_and_a_colour(bool? pass, string text, string css) =>
        Assert.Equal((text, css), Fmt.Verdict(pass));

    [Theory]
    [InlineData(StepStates.Ready, "Ready")]
    [InlineData(StepStates.Running, "Working")]
    [InlineData(StepStates.Waiting, "Waiting")]
    [InlineData(StepStates.Done, "Done")]
    [InlineData(StepStates.Failed, "Failed")]
    [InlineData(StepStates.TimedOut, "Timed out")]
    [InlineData(StepStates.Locked, "Locked")]
    [InlineData(StepStates.Pending, "Not yet")]
    [InlineData("anything else", "Not yet")]
    public void Every_step_state_has_a_label(string state, string label) =>
        Assert.Equal(label, Fmt.StateLabel(state));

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
