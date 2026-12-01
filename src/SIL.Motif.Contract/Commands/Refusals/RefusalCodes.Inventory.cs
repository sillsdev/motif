namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The inventory page asked for is not one of the pages the summary lists.</summary>
    public const string InventoryUnknownPage = "inventory.unknown-page";

    /// <summary>The Baseline's saved copy is missing from disk, so its grammar cannot be counted.</summary>
    public const string InventoryBaselineUnavailable = "inventory.baseline-unavailable";
}
