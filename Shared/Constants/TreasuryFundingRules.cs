using System;

namespace Imperial2030.Shared.Constants;

/// <summary>
/// Funding split rules for nation expenditures that may be topped up from the controller's personal cash.
///
/// Source: Imperial-2030-Rules.pdf p.7 ("Separate Funds"):
/// "The players hold the treasuries they control in trust. They are not allowed to dispose of the
/// treasuries personally nor lend or give away money from the treasury. However, they are allowed to
/// give personal cash to the treasury at any time in order to support it financially."
///
/// Shared between Server engines, replay, bots, and Client UI so every caller computes the exact same
/// treasury-first funding split.
/// </summary>
public static class TreasuryFundingRules
{
    public static bool CanAfford(int treasury, int controllerCash, int cost)
        => treasury + controllerCash >= cost;

    public static (int FromTreasury, int FromPersonal) ComputeSplit(int treasury, int controllerCash, int cost)
    {
        int clampedTreasury = Math.Max(0, treasury);
        int fromTreasury = Math.Min(clampedTreasury, cost);
        int fromPersonal = Math.Max(0, cost - fromTreasury);
        return (fromTreasury, fromPersonal);
    }
}
