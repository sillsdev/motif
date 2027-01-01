using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host;

/// <summary>
/// Single owner of every per-user data folder, worker-root family, store sidecar suffix and Trial scratch path
/// Motif reads or writes.
/// </summary>
/// <remarks>
/// Excludes the installed assistant package folder in <see cref="Platform.InstallLayout.AgentPackageFolder()"/>.
/// Raw literals for these names are banned elsewhere under <c>src/</c>.
/// </remarks>
public static class MotifDataPaths
{
    /// <summary>Worker-root family holding retained Assessment run directories.</summary>
    public const string AssessmentRunsFolder = "assessment-runs";

    /// <summary>Worker-root family holding shared retained Assessment source directories.</summary>
    public const string AssessmentSourcesFolder = "assessment-sources";

    /// <summary>Worker-root family holding published Baseline directories.</summary>
    public const string BaselinesFolder = "baselines";

    /// <summary>Suffix of the files beside a published Baseline that hold what the Guide reads print from it.</summary>
    public const string GuideReadSuffix = ".guide-read";

    /// <summary>Worker-root folder holding disposable PanGloss workspace trees.</summary>
    public const string PanGlossFolder = "pangloss";

    /// <summary>Subfolder under <see cref="PanGlossFolder"/> holding active workspace payloads.</summary>
    public const string PanGlossWorkFolder = "work";

    /// <summary>Subfolder under <see cref="PanGlossFolder"/> holding ownership markers for startup cleanup.</summary>
    public const string PanGlossMarkersFolder = "markers";

    /// <summary>Worker-root folder holding recorded PanGloss invocation files.</summary>
    public const string PanGlossInvocationsFolder = "pangloss-invocations";

    /// <summary>Worker-root folder holding per-project deferred release markers.</summary>
    public const string PendingReleaseFolder = "pending-release";

    /// <summary>Worker-root folder holding markers recording when a known project folder was first absent.</summary>
    public const string MissingProjectsFolder = "missing-projects";

    /// <summary>Worker-root folder holding per-entry project store ownership markers.</summary>
    public const string EntryOwnersFolder = "entry-owners";

    /// <summary>Worker-root folder holding derived Parsimony artifact trees.</summary>
    public const string ParsimonyFolder = "p";

    /// <summary>Worker-root folder holding private Trial copies when <see cref="MotifSettings.TrialScratchRoot"/> is unset.</summary>
    public const string TrialScratchFolder = "trial-scratch";

    /// <summary>Worker-root folder holding daily CLI and MCP call logs.</summary>
    public const string CallsFolder = "calls";

    /// <summary>File name of the per-user machine SQLite store inside the worker root.</summary>
    public const string MachineDatabaseFileName = "motif.db";

    /// <summary>File name of the per-installation identity stored beside <c>scripture-local.json</c>.</summary>
    public const string InstallationIdFileName = "installation-id";

    /// <summary>Suffix of the store sidecar folder holding durable Trial evidence exports.</summary>
    public const string TrialExportsSuffix = ".trial-exports";

    /// <summary>Suffix of the store sidecar folder holding review report reading and trace artifacts.</summary>
    public const string ReviewReadingsSuffix = ".review-readings";

    /// <summary>Suffix of the store sidecar folder holding captured review input artifacts.</summary>
    public const string ReviewInputsSuffix = ".review-inputs";

    /// <summary>Suffix of the store sidecar folder holding partial before-evidence observations.</summary>
    public const string ReviewBeforeSuffix = ".review-before";

    /// <summary>Suffix of the store sidecar folder holding the finished words of stopped parses.</summary>
    public const string ParseResumeSuffix = ".parse-resume";

    /// <summary>Suffix of the store sidecar folder holding Trial review evidence ledgers.</summary>
    public const string ReviewEvidenceSuffix = ".review-evidence";

    /// <summary>Suffix of the store sidecar folder holding content-addressed job word lists.</summary>
    public const string JobInputsSuffix = ".job-inputs";

    /// <summary>Suffix of the project sidecar folder holding store safety and pre-restore backups.</summary>
    public const string BackupsSuffix = ".motif-backups";

    /// <summary>Suffix of the project sidecar folder holding Apply restore points.</summary>
    public const string RestorePointSuffix = ".motif-restore";

    /// <summary>Motif's per-user folder under the supplied <paramref name="userDataHome"/>.</summary>
    public static string UserRoot(string userDataHome) => Path.Combine(userDataHome, "SIL", "Motif");

    /// <summary>The default worker root under the active <see cref="Host.UserDataHome"/>.</summary>
    public static string DefaultWorkerRoot => UserRoot(Host.UserDataHome.Path);

    /// <summary>The worker root from <see cref="MotifSettings.WorkerRoot"/>, or <see cref="DefaultWorkerRoot"/>.</summary>
    public static string ResolveWorkerRoot() =>
        MotifSettings.NonBlank(MotifSettings.WorkerRoot) ?? DefaultWorkerRoot;

    /// <summary>The per-user default proposal checks file under the active <see cref="Host.UserDataHome"/>.</summary>
    public static string DefaultProposalChecks => Path.Combine(RequireUserRoot(), "default-proposal-checks.json");

    /// <summary>The per-user default proposal checks file under <paramref name="userDataHome"/>.</summary>
    public static string DefaultProposalChecksIn(string userDataHome) =>
        Path.Combine(UserRoot(userDataHome), "default-proposal-checks.json");

    /// <summary>The per-user local Scripture state file under the active <see cref="Host.UserDataHome"/>.</summary>
    public static string ScriptureLocal => Path.Combine(RequireUserRoot(), "scripture-local.json");

    /// <summary>The per-user local Scripture state file under <paramref name="userDataHome"/>.</summary>
    public static string ScriptureLocalIn(string userDataHome) =>
        Path.Combine(UserRoot(userDataHome), "scripture-local.json");

    /// <summary>The installation identity file under the active <see cref="Host.UserDataHome"/>.</summary>
    public static string InstallationId => Path.Combine(RequireUserRoot(), InstallationIdFileName);

    /// <summary>The installation identity file beside <paramref name="scriptureLocalPath"/>.</summary>
    public static string InstallationIdBeside(string scriptureLocalPath) => Path.Combine(
        Path.GetDirectoryName(scriptureLocalPath) ??
            throw new IOException("The local Scripture file has no parent directory."),
        InstallationIdFileName);

    /// <summary>The per-user corpus parse index cache folder.</summary>
    public static string RealizesParseIndexCache =>
        Path.Combine(UserRoot(Host.UserDataHome.Path), "cache", "realizes-parse-index");

    /// <summary>The per-user advisory <c>check</c> before-side parse cache folder.</summary>
    public static string CheckBeforeCache =>
        Path.Combine(UserRoot(Host.UserDataHome.Path), "cache", "check-before");

    /// <summary>The per-user SLDR cache folder under the active <see cref="Host.UserDataHome"/>.</summary>
    public static string SldrCache => Path.Combine(RequireUserRoot(), "cache", "sldr");

    /// <summary>The per-user SLDR cache folder under <paramref name="userDataHome"/>.</summary>
    public static string SldrCacheIn(string userDataHome) =>
        Path.Combine(UserRoot(userDataHome), "cache", "sldr");

    /// <summary>
    /// The isolated SLDR cache folder when <see cref="MotifSettings.UserDataHome"/> is explicitly configured,
    /// or null so callers keep the default shared SLDR cache.
    /// </summary>
    public static string? TrySldrCache() =>
        MotifSettings.NonBlank(MotifSettings.UserDataHome) is { } configured
            ? SldrCacheIn(MachineScope.FullPath(configured))
            : null;

    /// <summary>The per-user folder holding tunnel process registry records.</summary>
    public static string TunnelProcesses => Path.Combine(UserRoot(Host.UserDataHome.Path), "tunnel-processes");

    /// <summary>The private Trial copies folder inside <paramref name="workerRoot"/>.</summary>
    public static string TrialScratch(string workerRoot) => Path.Combine(workerRoot, TrialScratchFolder);

    /// <summary>The root folder that holds private Trial copies.</summary>
    public static string TrialScratchRoot =>
        MotifSettings.NonBlank(MotifSettings.TrialScratchRoot) ?? TrialScratch(ResolveWorkerRoot());

    /// <summary>A file under the machine-wide shared application data folder on Windows.</summary>
    internal static string MachineDataFile(string fileName) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SIL", "Motif", fileName);

    /// <summary>The retained Assessment runs folder inside <paramref name="workerRoot"/>.</summary>
    public static string AssessmentRuns(string workerRoot) => Path.Combine(workerRoot, AssessmentRunsFolder);

    /// <summary>The shared Assessment sources folder inside <paramref name="workerRoot"/>.</summary>
    public static string AssessmentSources(string workerRoot) => Path.Combine(workerRoot, AssessmentSourcesFolder);

    /// <summary>The published Baselines folder inside <paramref name="workerRoot"/>.</summary>
    public static string Baselines(string workerRoot) => Path.Combine(workerRoot, BaselinesFolder);

    /// <summary>The PanGloss workspace root folder inside <paramref name="workerRoot"/>.</summary>
    public static string PanGloss(string workerRoot) => Path.Combine(workerRoot, PanGlossFolder);

    /// <summary>The PanGloss workspace payloads folder inside <paramref name="workerRoot"/>.</summary>
    public static string PanGlossWork(string workerRoot) =>
        Path.Combine(workerRoot, PanGlossFolder, PanGlossWorkFolder);

    /// <summary>The PanGloss workspace markers folder inside <paramref name="workerRoot"/>.</summary>
    public static string PanGlossMarkers(string workerRoot) =>
        Path.Combine(workerRoot, PanGlossFolder, PanGlossMarkersFolder);

    /// <summary>The PanGloss invocation records folder inside <paramref name="workerRoot"/>.</summary>
    public static string PanGlossInvocations(string workerRoot) =>
        Path.Combine(workerRoot, PanGlossInvocationsFolder);

    /// <summary>The pending-release markers folder inside <paramref name="workerRoot"/>.</summary>
    public static string PendingRelease(string workerRoot) => Path.Combine(workerRoot, PendingReleaseFolder);

    /// <summary>The missing-project markers folder inside <paramref name="workerRoot"/>.</summary>
    public static string MissingProjects(string workerRoot) => Path.Combine(workerRoot, MissingProjectsFolder);

    /// <summary>The per-entry ownership markers root folder inside <paramref name="workerRoot"/>.</summary>
    public static string EntryOwners(string workerRoot) => Path.Combine(workerRoot, EntryOwnersFolder);

    /// <summary>The ownership marker path for <paramref name="key"/> in <paramref name="family"/> inside <paramref name="workerRoot"/>.</summary>
    public static string EntryOwner(string workerRoot, string family, string key) =>
        Path.Combine(workerRoot, EntryOwnersFolder, family, key);

    /// <summary>The derived Parsimony artifacts folder inside <paramref name="workerRoot"/>.</summary>
    public static string Parsimony(string workerRoot) => Path.Combine(workerRoot, ParsimonyFolder);

    /// <summary>The daily call logs folder inside <paramref name="workerRoot"/>.</summary>
    public static string Calls(string workerRoot) => Path.Combine(workerRoot, CallsFolder);

    /// <summary>The machine SQLite database path inside <paramref name="workerRoot"/>.</summary>
    public static string MachineDatabase(string workerRoot) => Path.Combine(workerRoot, MachineDatabaseFileName);

    /// <summary>The affected-screen scratch folder inside <paramref name="workerRoot"/>.</summary>
    public static string AffectedScreenScratch(string workerRoot) =>
        Path.Combine(workerRoot, "scratch", "affected-screen");

    /// <summary>The affected-screen cascade layer cache folder inside <paramref name="workerRoot"/>.</summary>
    public static string AffectedScreenCache(string workerRoot) =>
        Path.Combine(workerRoot, "scratch", "affected-screen-cache");

    /// <summary>The durable Trial evidence sidecar folder for <paramref name="storePath"/>.</summary>
    public static string TrialExports(string storePath) => storePath + TrialExportsSuffix;

    /// <summary>The review readings and trace sidecar folder for <paramref name="storePath"/>.</summary>
    public static string ReviewReadings(string storePath) => storePath + ReviewReadingsSuffix;

    /// <summary>The captured review inputs sidecar folder for <paramref name="storePath"/>.</summary>
    public static string ReviewInputs(string storePath) => MachineScope.FullPath(storePath) + ReviewInputsSuffix;

    /// <summary>The partial before-evidence sidecar folder for <paramref name="storePath"/>.</summary>
    public static string ReviewBefore(string storePath) => MachineScope.FullPath(storePath) + ReviewBeforeSuffix;

    /// <summary>The stopped-parse sidecar folder for <paramref name="storePath"/>.</summary>
    public static string ParseResume(string storePath) => MachineScope.FullPath(storePath) + ParseResumeSuffix;

    /// <summary>The review evidence ledger sidecar folder for <paramref name="storePath"/>.</summary>
    public static string ReviewEvidence(string storePath) => MachineScope.FullPath(storePath) + ReviewEvidenceSuffix;

    /// <summary>The job word lists sidecar folder for <paramref name="storePath"/>.</summary>
    public static string JobInputs(string storePath) => MachineScope.FullPath(storePath) + JobInputsSuffix;

    /// <summary>The store backups folder beside a project with <paramref name="projectStem"/>.</summary>
    public static string Backups(string parentDirectory, string projectStem) =>
        Path.Combine(parentDirectory, projectStem + BackupsSuffix);

    /// <summary>The store backups folder for the project at <paramref name="fwDataPath"/> and its store.</summary>
    public static string BackupsFor(string storePath, string fwDataPath) => Backups(
        Path.GetDirectoryName(MachineScope.FullPath(storePath))!,
        Path.GetFileNameWithoutExtension(fwDataPath));

    /// <summary>The Apply restore-point folder beside a project with <paramref name="projectStem"/>.</summary>
    public static string RestorePoints(string parentDirectory, string projectStem) =>
        Path.Combine(parentDirectory, projectStem + RestorePointSuffix);

    private static string RequireUserRoot()
    {
        var home = Host.UserDataHome.Path;
        if (string.IsNullOrWhiteSpace(home))
            throw new InvalidOperationException("The per-user data directory is unavailable.");
        return UserRoot(home);
    }
}
