using System.Globalization;

namespace AiHedgeFund.Contracts.Model;

/// <summary>
/// How much people were posting about a stock in the days up to a decision date: the daily
/// average of the last <see cref="RecentDays"/> days, and of the days before them. Purely
/// advisory context — it never changes an agent's signal, it only tells the agent whether
/// the name was quiet or crowded when the decision was taken.
/// </summary>
public sealed class Crowding
{
    public const int RecentDays = 7;

    public required string Asset { get; init; }
    public required string AsOf { get; init; }

    /// <summary>Average mentions per day over the last <see cref="RecentDays"/> days up to <see cref="AsOf"/>.</summary>
    public double RecentDailyMentions { get; init; }

    /// <summary>Average mentions per day over the days before those, or null when there were none.</summary>
    public double? PriorDailyMentions { get; init; }

    public int PriorDays { get; init; }
    public string Source { get; init; } = "assetfeed:get_chart_data";

    /// <summary>Recent over prior, or null when there is no prior period or it had no mentions.</summary>
    public double? Ratio => PriorDailyMentions is > 0 ? RecentDailyMentions / PriorDailyMentions : null;

    private static string Count(double value) =>
        Math.Round(value).ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>One plain-English line suitable for injecting into an LLM prompt as context.</summary>
    public string ToContextLine()
    {
        var line = $"Social mentions of {Asset} up to {AsOf}: {Count(RecentDailyMentions)} a day over the last {RecentDays} days";
        if (Ratio is { } ratio)
            line += $", {ratio.ToString("0.0", CultureInfo.InvariantCulture)}x the {PriorDays}-day average before that " +
                    $"({Count(PriorDailyMentions!.Value)} a day)";
        return line + ". A crowded name can mean the move is already priced in. Context only, not a forecast.";
    }
}
