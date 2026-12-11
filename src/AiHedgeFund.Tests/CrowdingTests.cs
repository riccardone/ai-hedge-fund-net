using System.Net;
using AiHedgeFund.Contracts.Model;
using AiHedgeFund.Data.AssetFeed;
using AiHedgeFund.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiHedgeFund.Tests;

/// <summary>
/// Covers the optional crowding context: the <see cref="Crowding"/> line, the no-lookahead
/// <see cref="AssetFeedCrowdingProvider.Parse"/>, and the degrade-safe provider, which must be a
/// clean no-op unless enabled with a key and must never throw.
/// </summary>
[TestFixture]
public class CrowdingTests
{
    private static readonly DateOnly Today = new(2026, 12, 11);

    private static string Series(params (string Date, double Value)[] points) =>
        "{\"success\":true,\"data\":{\"kind\":\"mentions\",\"series\":[" +
        string.Join(",", points.Select(p => $"{{\"date\":\"{p.Date}\",\"value\":{p.Value}}}")) +
        "]},\"meta\":null}";

    private static CrowdingOptions Active() => new() { Enabled = true, ApiKey = "test-key" };

    private static AssetFeedCrowdingProvider NewProvider(CrowdingOptions options, HttpMessageHandler handler)
    {
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://assetfeed.test/") };
        return new AssetFeedCrowdingProvider(new FakeHttpClientFactory(client), options,
            NullLogger<AssetFeedCrowdingProvider>.Instance, new FixedTime(Today));
    }

    private sealed class FixedTime(DateOnly day) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }

    private sealed class CapturingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Uri? LastUri { get; private set; }
        public string? LastAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastUri = request.RequestUri;
            LastAuthorization = request.Headers.TryGetValues("Authorization", out var v) ? string.Join(",", v) : null;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("boom");
    }

    // ==== Parse =========================================================

    [Test]
    public void Parse_SplitsTheRecentWeekFromTheWeeksBefore_AndReadsNothingAfterTheDecisionDate()
    {
        var json = Series(
            ("2026-11-10", 999),   // 30 days before: outside the window
            ("2026-11-20", 100), ("2026-11-27", 100), ("2026-12-03", 100), // prior
            ("2026-12-04", 300), ("2026-12-10", 500),                      // recent week
            ("2026-12-11", 9000)); // after the decision date: lookahead, never read

        var c = AssetFeedCrowdingProvider.Parse(json, "NVDA", new DateOnly(2026, 12, 10));

        Assert.That(c, Is.Not.Null);
        Assert.That(c!.RecentDailyMentions, Is.EqualTo(400));
        Assert.That(c.PriorDailyMentions, Is.EqualTo(100));
        Assert.That(c.PriorDays, Is.EqualTo(3));
        Assert.That(c.Ratio, Is.EqualTo(4.0));
        Assert.That(c.AsOf, Is.EqualTo("2026-12-10"));
    }

    [Test]
    public void Parse_NoValueInTheRecentWeek_IsNothing()
    {
        var json = Series(("2026-11-20", 100), ("2026-12-03", 100));

        Assert.That(AssetFeedCrowdingProvider.Parse(json, "NVDA", new DateOnly(2026, 12, 10)), Is.Null);
    }

    [Test]
    public void Parse_OnlyTheRecentWeek_HasNoRatio()
    {
        var c = AssetFeedCrowdingProvider.Parse(Series(("2026-12-09", 40)), "NVDA", new DateOnly(2026, 12, 10));

        Assert.That(c!.PriorDailyMentions, Is.Null);
        Assert.That(c.Ratio, Is.Null);
        Assert.That(c.ToContextLine(), Does.Not.Contain("x the"));
    }

    [TestCase("not json")]
    [TestCase("{\"success\":false,\"error\":{\"code\":\"credits_exhausted\"}}")]
    [TestCase("{\"success\":true,\"data\":{\"series\":[{\"date\":\"2026-12-09\",\"value\":null}]}}")]
    public void Parse_AnUnexpectedPayload_IsNothing(string json)
    {
        Assert.That(AssetFeedCrowdingProvider.Parse(json, "NVDA", new DateOnly(2026, 12, 10)), Is.Null);
    }

    [Test]
    public void ToContextLine_NamesTheStockTheDateAndTheRatio()
    {
        var line = new Crowding
        {
            Asset = "NVDA", AsOf = "2026-12-10", RecentDailyMentions = 1240, PriorDailyMentions = 540, PriorDays = 23
        }.ToContextLine();

        Assert.That(line, Does.Contain("NVDA up to 2026-12-10"));
        Assert.That(line, Does.Contain("1,240 a day over the last 7 days"));
        Assert.That(line, Does.Contain("2.3x the 23-day average before that (540 a day)"));
        Assert.That(line, Does.Contain("Context only, not a forecast."));
    }

    // ==== Provider ======================================================

    [Test]
    public void Disabled_OrWithoutAKey_SendsNothing()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, Series(("2026-12-10", 1)));

        Assert.That(NewProvider(new CrowdingOptions { ApiKey = "k" }, handler)
            .TryGetCrowding("NVDA", new DateTime(2026, 12, 10), out var off), Is.False);
        Assert.That(NewProvider(new CrowdingOptions { Enabled = true }, handler)
            .TryGetCrowding("NVDA", new DateTime(2026, 12, 10), out var unkeyed), Is.False);
        Assert.That(off, Is.Null);
        Assert.That(unkeyed, Is.Null);
        Assert.That(handler.Calls, Is.Zero);
    }

    [Test]
    public void AsksForTheShortestHistoryThatReachesAMonthBeforeTheDecisionDate_WithTheKey_Once()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, Series(("2026-11-01", 10)));
        var provider = NewProvider(Active(), handler);

        Assert.That(provider.TryGetCrowding("nvda", new DateTime(2026, 11, 2), out var c), Is.True);
        provider.TryGetCrowding("NVDA", new DateTime(2026, 11, 2), out _);

        Assert.That(c!.Asset, Is.EqualTo("NVDA"));
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That(handler.LastUri!.Query, Does.Contain("class=stock"));
        Assert.That(handler.LastUri.Query, Does.Contain("identifier=NVDA"));
        Assert.That(handler.LastUri.Query, Does.Contain("kind=mentions"));
        Assert.That(handler.LastUri.Query, Does.Contain("days=90")); // 39 days back + 30 > 30
        Assert.That(handler.LastAuthorization, Is.EqualTo("Bearer test-key"));
    }

    [Test]
    public void ARecentDecisionDate_AsksForThirtyDays()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, Series(("2026-12-10", 10)));

        NewProvider(Active(), handler).TryGetCrowding("NVDA", Today.ToDateTime(TimeOnly.MinValue), out _);

        Assert.That(handler.LastUri!.Query, Does.Contain("days=30"));
    }

    [Test]
    public void ADecisionDateTenDaysAgo_AsksForNinetyDays_SoTheMonthBeforeItIsThere()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, Series(("2026-12-01", 10)));

        NewProvider(Active(), handler).TryGetCrowding("NVDA", new DateTime(2026, 12, 1), out _);

        Assert.That(handler.LastUri!.Query, Does.Contain("days=90"));
    }

    [Test]
    public void ADecisionDateOlderThanTheApiHolds_SendsNothing()
    {
        var handler = new CapturingHandler(HttpStatusCode.OK, Series(("2025-01-01", 10)));

        Assert.That(NewProvider(Active(), handler).TryGetCrowding("NVDA", new DateTime(2025, 12, 1), out var c), Is.False);
        Assert.That(c, Is.Null);
        Assert.That(handler.Calls, Is.Zero);
    }

    [TestCase(HttpStatusCode.UnprocessableEntity)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    public void ARefusal_IsNothing_AndIsNotAskedAgain(HttpStatusCode status)
    {
        var handler = new CapturingHandler(status, "{\"success\":false}");
        var provider = NewProvider(Active(), handler);

        Assert.That(provider.TryGetCrowding("NVDA", new DateTime(2026, 12, 10), out var c), Is.False);
        provider.TryGetCrowding("NVDA", new DateTime(2026, 12, 10), out _);

        Assert.That(c, Is.Null);
        Assert.That(handler.Calls, Is.EqualTo(1));
    }

    [Test]
    public void ANetworkFailure_NeverThrows()
    {
        var provider = NewProvider(Active(), new ThrowingHandler());

        Assert.That(() => provider.TryGetCrowding("NVDA", new DateTime(2026, 12, 10), out _), Throws.Nothing);
        Assert.That(provider.TryGetCrowding("NVDA", new DateTime(2026, 12, 10), out var c), Is.False);
        Assert.That(c, Is.Null);
    }
}
