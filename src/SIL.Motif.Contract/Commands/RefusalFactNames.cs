namespace SIL.Motif.Contract.Commands;

/// <summary>
/// Names of <see cref="Refusal.Facts"/> entries that a caller branches on, not only displays.
/// </summary>
public static class RefusalFactNames
{
    /// <summary>
    /// Present, with the value <c>true</c>, on a parser-unavailable refusal whose cause is that no PanGloss
    /// executable was found. Absent when PanGloss was found but could not be run.
    /// </summary>
    public const string ParserNotFound = "parserNotFound";

    /// <summary>The full path of a refused Motif store file, on a <see cref="RefusalCodes.StoreOtherVersion"/> refusal.</summary>
    public const string StorePath = "storePath";

    /// <summary>The project file a refused store is registered to, on a <see cref="RefusalCodes.StoreOtherProject"/> refusal.</summary>
    public const string RegisteredProjectPath = "registeredProjectPath";

    /// <summary>
    /// Present, with the file's path, on a project-store refusal whose cause is that the <c>.use.lock</c> file
    /// beside the Motif store is missing, as when the store was copied or moved without it.
    /// </summary>
    public const string StoreLockMissing = "storeLockMissing";

    /// <summary>Present, as "true", on a store.other-version refusal whose store is older and a normal open upgrades it.</summary>
    public const string StoreUpgradable = "storeUpgradable";

    /// <summary>Present, as "true", on an <c>open</c> refusal that came after it had already upgraded the store; the backup and report are named beside it.</summary>
    public const string StoreUpgraded = "storeUpgraded";

    /// <summary>The pre-upgrade backup folder an <c>open</c> took, on a refusal that came after the upgrade.</summary>
    public const string StoreBackupDirectory = "storeBackupDirectory";

    /// <summary>The <c>upgrade.json</c> an <c>open</c> wrote, on a refusal that came after the upgrade.</summary>
    public const string StoreUpgradeReport = "storeUpgradeReport";

    /// <summary>Present, as "true", on a store.other-version refusal whose store a newer Motif made: never reset or deleted; install the newer Motif or restore a pre-upgrade backup.</summary>
    public const string StoreNewer = "storeNewer";

    /// <summary>The backup folder taken before an upgrade, on a <see cref="RefusalCodes.StoreUpgradeFailed"/> refusal; <c>motif store restore</c> takes it.</summary>
    public const string BackupPath = "backupPath";

    /// <summary>Where a <see cref="RefusalCodes.StoreUpgradeFailed"/> refusal stopped: <c>backup</c>, <c>build</c> or <c>swap</c>.</summary>
    public const string FailedStep = "failedStep";

    /// <summary>Fact key for the parser refusal code on a grammarcheck.not-run refusal.</summary>
    public const string LastParserRefusalCode = "lastParserRefusalCode";

    /// <summary>Fact key for the parser refusal reason on a grammarcheck.not-run refusal.</summary>
    public const string LastParserRefusalReason = "lastParserRefusalReason";

    /// <summary>Fact key for the parser refusal message on a grammarcheck.not-run refusal.</summary>
    public const string LastParserRefusalMessage = "lastParserRefusalMessage";

    /// <summary>Prefix for parser fact keys on a grammarcheck.not-run refusal.</summary>
    public const string LastParserRefusalFactPrefix = "lastParserRefusal.fact.";

    /// <summary>
    /// On an apply refusal from a staging command's <c>--apply</c>: what the refused call left in the pending changes.
    /// <see cref="StagedNone"/> (nothing of its own, the earlier pending changes are as they were),
    /// <see cref="StagedLeft"/> (its change is still staged, because the pending changes held more than it staged) or
    /// <see cref="StagedUnknown"/> (the store could not be read, so it is not known).
    /// </summary>
    public const string Staged = "staged";

    /// <summary>The <see cref="Staged"/> value when the refused call left nothing of its own staged.</summary>
    public const string StagedNone = "none";

    /// <summary>The <see cref="Staged"/> value when the refused call's change is still staged; <c>remove-pending-change</c> takes it out.</summary>
    public const string StagedLeft = "left";

    /// <summary>The <see cref="Staged"/> value when the pending changes could not be read; <c>pending-changes</c> shows them.</summary>
    public const string StagedUnknown = "unknown";

    /// <summary>Fact key on an agent.human-only refusal of remove-pending-change: the change ids a person staged, comma-joined.</summary>
    public const string PersonChangeIds = "personChangeIds";

    /// <summary>Fact key on an agent.human-only refusal of remove-pending-change: the change ids with no recorded author, comma-joined.</summary>
    public const string UnknownAuthorChangeIds = "unknownAuthorChangeIds";

    /// <summary>The project setting that lets an agent remove changes with no recorded author; named on an agent.human-only refusal that holds such changes.</summary>
    public const string UnattributedSetting = "setting";

    /// <summary>The setting name <see cref="UnattributedSetting"/> carries.</summary>
    public const string MayRemoveUnattributedSetting = "[agents] may-remove-unattributed";
}
