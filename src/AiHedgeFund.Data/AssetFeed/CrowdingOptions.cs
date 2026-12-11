namespace AiHedgeFund.Data.AssetFeed;

/// <summary>
/// Configuration for optional social-crowding context from AssetFeed. Off by default; the
/// provider is only <see cref="Active"/> when it is explicitly enabled AND an API key is present.
/// Bound from the "Crowding" configuration section.
/// </summary>
public sealed class CrowdingOptions
{
    public const string SectionName = "Crowding";

    public bool Enabled { get; set; } = false;
    public string BaseUrl { get; set; } = "https://api.assetfeed.com";
    public string? ApiKey { get; set; }
    public double TimeoutSeconds { get; set; } = 8.0;

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>Crowding only does anything when both enabled and keyed.</summary>
    public bool Active => Enabled && HasKey;
}
