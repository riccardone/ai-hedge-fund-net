using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using AiHedgeFund.Contracts;
using AiHedgeFund.Contracts.Model;
using Microsoft.Extensions.Logging;

namespace AiHedgeFund.Data.AssetFeed;

/// <summary>
/// Degrade-safe client over AssetFeed's get_chart_data endpoint (daily mentions of a stock).
/// One request per (symbol, date) per run, cached including misses: a failed, disabled or
/// out-of-range lookup returns false with a null value and never throws.
/// </summary>
public sealed class AssetFeedCrowdingProvider : ICrowdingProvider
{
    /// <summary>How many days before the decision date are read: the recent week and the weeks before it.</summary>
    public const int WindowDays = 30;

    /// <summary>The history lengths get_chart_data accepts, counted back from today.</summary>
    private static readonly int[] Lengths = { 30, 90, 365 };

    private readonly HttpClient _client;
    private readonly CrowdingOptions _options;
    private readonly ILogger<AssetFeedCrowdingProvider> _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Crowding?> _cache = new();

    public AssetFeedCrowdingProvider(
        IHttpClientFactory clientFactory,
        CrowdingOptions options,
        ILogger<AssetFeedCrowdingProvider> logger,
        TimeProvider? time = null)
    {
        _client = clientFactory.CreateClient("AssetFeed");
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public bool Enabled => _options.Active;

    public bool TryGetCrowding(string symbol, DateTime asOf, out Crowding? crowding)
    {
        crowding = null;
        if (!Enabled || string.IsNullOrWhiteSpace(symbol))
            return false;

        var sym = symbol.Trim().ToUpperInvariant();
        var day = DateOnly.FromDateTime(asOf);
        crowding = _cache.GetOrAdd($"{sym}|{day:yyyy-MM-dd}", _ => Fetch(sym, day));
        return crowding is not null;
    }

    private Crowding? Fetch(string symbol, DateOnly day)
    {
        // The API counts its history back from today, so pick the shortest length that still
        // reaches WindowDays before the decision date; an older date is skipped without a call.
        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        var back = Math.Max(0, today.DayNumber - day.DayNumber);
        var days = Lengths.FirstOrDefault(n => n >= back + WindowDays);
        if (days == 0)
            return null;

        try
        {
            var url = $"api/v2/get_chart_data?class=stock&identifier={Uri.EscapeDataString(symbol)}&kind=mentions&days={days}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_options.ApiKey}");

            var timeout = _options.TimeoutSeconds <= 0 ? 8.0 : _options.TimeoutSeconds;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));

            // Synchronous over the async API to match the codebase's IHttpLib pattern.
            using var response = _client.SendAsync(request, cts.Token).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug("Crowding: HTTP {Status} for {Symbol} {Day}", (int)response.StatusCode, symbol, day);
                return null;
            }

            var json = response.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
            return Parse(json, symbol, day);
        }
        catch (Exception ex)
        {
            // Degrade-safe by contract: any failure leaves the agent exactly as it is today.
            _logger.LogDebug(ex, "Crowding unavailable for {Symbol} {Day}", symbol, day);
            return null;
        }
    }

    /// <summary>
    /// Reads the daily mentions up to and including <paramref name="asOf"/> (never after it: no
    /// lookahead), over the <see cref="WindowDays"/> days before it. Null when the recent week has
    /// no value or the payload is not what is expected.
    /// </summary>
    public static Crowding? Parse(string json, string symbol, DateOnly asOf)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("series", out var series) ||
                series.ValueKind != JsonValueKind.Array)
                return null;

            var recentFrom = asOf.AddDays(-Crowding.RecentDays);
            var windowFrom = asOf.AddDays(-WindowDays);
            var recent = new List<double>();
            var prior = new List<double>();

            foreach (var point in series.EnumerateArray())
            {
                if (!point.TryGetProperty("date", out var d) || d.ValueKind != JsonValueKind.String ||
                    !DateOnly.TryParseExact(d.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date) ||
                    !point.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number)
                    continue;

                if (date > asOf || date <= windowFrom)
                    continue;

                (date > recentFrom ? recent : prior).Add(v.GetDouble());
            }

            if (recent.Count == 0)
                return null;

            return new Crowding
            {
                Asset = symbol,
                AsOf = asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                RecentDailyMentions = recent.Average(),
                PriorDailyMentions = prior.Count > 0 ? prior.Average() : null,
                PriorDays = prior.Count
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
