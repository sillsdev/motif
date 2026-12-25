using System.Globalization;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;

namespace SIL.Motif.Commands;

/// <summary>
/// Opens a FieldWorks project summary without initializing <see cref="ProposalCommands"/> or registering
/// grammar operation handlers.
/// </summary>
public static class ProjectOpenCommand
{
    /// <summary>Opens the project store (upgrading if needed) and reads the project's identity summary.</summary>
    public static CommandOutcome<ProjectSummaryProjection> Open(OpenRequest request) =>
        BuildProjectSummary(request.FwDataPath, request.ProductVersion);

    private static CommandOutcome<ProjectSummaryProjection> BuildProjectSummary(string fwDataPath, string productVersion)
    {
        StoreOpenState? upgraded = null;
        try
        {
            var fullPath = ResolveProjectPath(fwDataPath);
            var store = ProjectStoreCommand.OpenAndUpgradeStore(fullPath, productVersion);
            if (store.Value is { State: StoreOpenState.Upgraded } done) upgraded = done;
            if (!store.Succeeded) return CommandOutcome<ProjectSummaryProjection>.Refused(store.Refusal!);
            var identity = FwDataIdentityReader.Read(fullPath);
            return CommandOutcome<ProjectSummaryProjection>.Success(
                new ProjectSummaryProjection(identity.Name, identity.LexicalEntryCount)
                { WritingSystems = identity.WritingSystems, Store = store.Value! });
        }
        catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
        {
            return CommandOutcome<ProjectSummaryProjection>.Refused(
                upgraded is null ? ProjectFileRefusal(ex) : AfterUpgrade(ProjectFileRefusal(ex), upgraded));
        }
    }

    // The project load failed after the store was upgraded, so the refusal still says what the upgrade did.
    private static Refusal AfterUpgrade(Refusal refusal, StoreOpenState upgraded)
    {
        var facts = new Dictionary<string, string>(refusal.Facts, StringComparer.Ordinal)
        {
            [RefusalFactNames.StoreUpgraded] = "true",
            ["fromSchema"] = upgraded.FromSchema?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["toSchema"] = upgraded.ToSchema?.ToString(CultureInfo.InvariantCulture) ?? "",
        };
        return new Refusal(refusal.Code, refusal.Reason,
            $"{refusal.Message} The Motif store was already upgraded.", facts);
    }

    internal static string ResolveProjectPath(string fwDataPath)
    {
        var full = MachineScope.FullPath(fwDataPath);
        if (!File.Exists(full))
            throw new FileNotFoundException($"Project file not found: '{full}'.", full);
        return full;
    }

    /// <summary>The bounded message for stored content that does not parse as a Proposal.</summary>
    internal static string UnreadableContentMessage(ContractParseException exception) =>
        DroppedGrammarClassifier.BoundMessage(
            "A stored Proposal or Draft could not be read as a Proposal: " + exception.Message);

    /// <summary>A project file that will not open, keyed by the same exception shape <see cref="ReasonFor"/> reads.</summary>
    internal static Refusal ProjectFileRefusal(Exception exception) =>
        new(ProjectFileRefusalCode(exception), ReasonFor(exception), exception.Message);

    private static string ProjectFileRefusalCode(Exception exception) => exception switch
    {
        FileNotFoundException or DirectoryNotFoundException => "project.not-found",
        ArgumentException => "project.invalid",
        KeyNotFoundException => "project.not-found",
        InvalidDataException => "store.inconsistent",
        _ => "project.refused",
    };

    /// <summary>A caught exception knows more than a broad catch does; anything else is refused, which does not retry.</summary>
    internal static FailureReason ReasonFor(Exception exception) => exception switch
    {
        NeedsReconciliationException => FailureReason.StoreInconsistent,
        FileNotFoundException or DirectoryNotFoundException => FailureReason.InvalidArgument,
        ArgumentException => FailureReason.InvalidArgument,
        KeyNotFoundException => FailureReason.NotFound,
        InvalidDataException => FailureReason.StoreInconsistent,
        _ => FailureReason.Refused,
    };
}
