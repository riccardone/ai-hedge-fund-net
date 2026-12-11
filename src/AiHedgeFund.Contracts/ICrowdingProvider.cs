using AiHedgeFund.Contracts.Model;

namespace AiHedgeFund.Contracts;

/// <summary>
/// Supplies optional social-crowding context for a (symbol, date). Implementations must be
/// degrade-safe: a failed lookup returns false and a null value, never throws, and never blocks
/// the trading flow. When <see cref="Enabled"/> is false the provider is a no-op.
/// </summary>
public interface ICrowdingProvider
{
    bool Enabled { get; }

    bool TryGetCrowding(string symbol, DateTime asOf, out Crowding? crowding);
}
