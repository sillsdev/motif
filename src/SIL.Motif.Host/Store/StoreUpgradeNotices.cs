using System.Globalization;

namespace SIL.Motif.Host.Store;

/// <summary>What a rebuilt store took from the older one.</summary>
/// <param name="Kept">Each table copied, with its rows.</param>
/// <param name="UnreadableTrials">The Trials whose declarations could not be read.</param>
internal sealed record StoreCarryResult(IReadOnlyDictionary<string, long> Kept, int UnreadableTrials = 0);

/// <summary>What one finished store upgrade tells the person: how far it went, what it kept and what it dropped.</summary>
/// <param name="StorePath">The upgraded store.</param>
/// <param name="FromSchema">The schema it was at.</param>
/// <param name="ToSchema">The schema it is at now.</param>
/// <param name="BackupDirectory">The backup taken first, which <c>motif store restore</c> takes; null when none was taken.</param>
/// <param name="ReceiptPath">The backup's receipt.</param>
/// <param name="DroppedCounts">Each table not carried, with the rows it held.</param>
/// <param name="StoreName">What the store is called in the message: the project store, or the machine store.</param>
/// <param name="KeptCounts">Each table the upgrade copied, with its rows.</param>
/// <param name="UnreadableTrials">The Trials whose declarations could not be read; the backup keeps them.</param>
public sealed record StoreUpgradeNotice(string StorePath, int FromSchema, int ToSchema, string? BackupDirectory,
    string? ReceiptPath, IReadOnlyDictionary<string, long> DroppedCounts, string StoreName = "project store",
    IReadOnlyDictionary<string, long>? KeptCounts = null, int UnreadableTrials = 0)
{
    /// <summary>The tables copied, with their rows; empty when none was.</summary>
    public IReadOnlyDictionary<string, long> Kept => KeptCounts ?? new Dictionary<string, long>();

    private string Listed(Func<string, bool> which) => string.Join(", ", DroppedCounts
        .Where(pair => pair.Value > 0 && which(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .Select(pair => $"{pair.Key} ({pair.Value.ToString(CultureInfo.InvariantCulture)})"));

    /// <summary>The sentence a surface shows after an upgrade.</summary>
    public string Message
    {
        get
        {
            if (KeptCounts is not null)
            {
                var proposals = Kept.GetValueOrDefault("Proposals").ToString(CultureInfo.InvariantCulture);
                var receipts = Kept.GetValueOrDefault("Receipts").ToString(CultureInfo.InvariantCulture);
                var others = Kept.Where(pair => pair.Key is not ("Proposals" or "Receipts") && pair.Value > 0)
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"{pair.Key} ({pair.Value.ToString(CultureInfo.InvariantCulture)})").ToArray();
                var saved = Listed(table => SavedResultCounts.Tables.Contains(table));
                var rebuilt = Listed(table => !SavedResultCounts.Tables.Contains(table) && StoreCarry.Recomputable.ContainsKey(table));
                var removed = Listed(table => !StoreCarry.Recomputable.ContainsKey(table));
                return $"Motif store upgraded: kept {proposals} Proposals and {receipts} Receipts" +
                    (others.Length == 0 ? "" : ", and " + string.Join(", ", others)) +
                    (saved.Length == 0 ? "" : "; deleted saved results: " + saved) +
                    (removed.Length == 0 ? "" : "; this Motif no longer keeps: " + removed) +
                    "; dropped what Motif rebuilds as needed" + (rebuilt.Length == 0 ? "." : ": " + rebuilt + ".") +
                    (UnreadableTrials == 0 ? "" : $" The declarations of {UnreadableTrials.ToString(CultureInfo.InvariantCulture)} " +
                        "Trial(s) could not be read; the backup keeps the old store.") +
                    (BackupDirectory is null ? "" : $" The old store is kept at {BackupDirectory}; `motif store restore` brings it back.") +
                    (saved.Length == 0 ? "" : " Next: run `motif baseline capture --project <fwdata>`, then Trial again each Proposal you still need.");
            }
            var dropped = DroppedCounts.Where(pair => pair.Value > 0).OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key} ({pair.Value.ToString(CultureInfo.InvariantCulture)})").ToArray();
            return $"Your Motif {StoreName} was upgraded from schema {FromSchema} to {ToSchema}; " +
                $"a backup is at {BackupDirectory}; these results were dropped: " +
                (dropped.Length == 0 ? "none" : string.Join(", ", dropped)) + ". They stay in the backup.";
        }
    }
}

/// <summary>
/// Carries a finished upgrade to the surface that caused it: a caller opens a scope, and every upgrade the code it
/// calls performs is added to the scope, across awaits. Where no scope is open, the notice only raises
/// <see cref="Upgraded"/>.
/// </summary>
public static class StoreUpgradeNotices
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Raised after every upgrade, for a window that shows one notice for the whole process.</summary>
    public static event Action<StoreUpgradeNotice>? Upgraded;

    /// <summary>Starts collecting the upgrades the current asynchronous request performs.</summary>
    public static IStoreUpgradeNoticeScope Begin()
    {
        var scope = new Scope(Current.Value);
        Current.Value = scope;
        return scope;
    }

    internal static void Record(StoreUpgradeNotice notice)
    {
        for (var scope = Current.Value; scope is not null; scope = scope.Parent)
            lock (scope.Notices) scope.Notices.Add(notice);
        Upgraded?.Invoke(notice);
    }

    private sealed class Scope(Scope? parent) : IStoreUpgradeNoticeScope
    {
        public Scope? Parent { get; } = parent;
        public List<StoreUpgradeNotice> Notices { get; } = [];

        IReadOnlyList<StoreUpgradeNotice> IStoreUpgradeNoticeScope.Notices
        {
            get { lock (Notices) return [.. Notices]; }
        }

        public void Dispose() => Current.Value = Parent;
    }
}

/// <summary>The upgrades one request performed, until it is disposed.</summary>
public interface IStoreUpgradeNoticeScope : IDisposable
{
    /// <summary>Every upgrade so far, oldest first.</summary>
    IReadOnlyList<StoreUpgradeNotice> Notices { get; }
}
