namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The inventory kind asked for is not one of the kinds the summary lists.</summary>
    public const string InventoryUnknownKind = "inventory.unknown-kind";

    /// <summary>The Baseline's saved copy is missing from disk, so its grammar cannot be counted.</summary>
    public const string InventoryBaselineUnavailable = "inventory.baseline-unavailable";
}
