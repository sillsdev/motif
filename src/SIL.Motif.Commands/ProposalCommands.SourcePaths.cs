using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>Validates Source paths on compose and keeps a Proposal from leaving an Active Source without a path.</summary>
public static partial class ProposalCommands
{
    private const string SourcePathWaysOut =
        "Give it a path with compose-set-source-path, or set it to Removed with compose-set-source-status";

    private static void CheckStoredSourcePaths(IReadOnlyList<OperationEnvelope> operations, string projectPath, Actor actor)
    {
        foreach (var operation in operations)
        {
            if (!SourcePathCheck.StoresPath(operation)) continue;
            if (SourcePathCheck.Check(SourcePathCheck.PathOf(operation), projectPath, actor) is { } refused)
                throw new SourceRefusalException(refused.Code, refused.Reason, refused.Message, refused.Facts);
        }
    }

    // Only what the Proposal's own operations strand: a Source already without its path is not held against it.
    private static Refusal? SourcePathRefusal(ProjectLocator project, Proposal envelope, string draftName)
    {
        if (!envelope.Operations.Any(SourcePathCheck.CanStrand)) return null;
        var before = ProjectReadCache.ReadSaved(project, (_, cache) => SourcePathCheck.Items(cache));
        var stranded = SourcePathCheck.After(before, envelope.Operations)
            .Where(pair => pair.Value.LacksRequiredPath() &&
                !(before.TryGetValue(pair.Key, out var was) && was.LacksRequiredPath()))
            .Select(pair => LabelFor(pair.Value.Id, pair.Key)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (stranded.Length == 0) return null;
        var named = string.Join(", ", stranded.Select(id => $"'{id}'"));
        return new Refusal(RefusalCodes.SourcePathMissing, FailureReason.InvalidArgument,
            $"Draft '{draftName}' cannot be finalized: it leaves an Active Source with no path ({named}), and every later " +
            $"Trial would be refused. {SourcePathWaysOut}, then finalize again.",
            Fact(("sourceId", string.Join(",", stranded)), ("draftName", draftName),
                ("proposalId", envelope.ProposalId.Value)));
    }

    // Reports absolute paths and clears that Finalize refuses unless paired with a path or Removed.
    private static IEnumerable<ComposeAdvisory> SourcePathAdvisories(LcmCache cache,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added)> results)
    {
        var machineLocal = results.SelectMany((result, index) => result.Added
                .Where(SourcePathCheck.StoresPath)
                .Select(operation => (Index: index, Path: SourcePathCheck.PathOf(operation)))
                .Where(item => SourcePathCheck.IsMachineLocal(item.Path))
                .Select(item => new ComposeAdvisory(ComposeAdvisoryCodes.SourceMachineLocalPath,
                    SourcePathCheck.MachineLocalMessage(item.Path), [item.Index])))
            .ToArray();
        var clears = results.SelectMany((result, index) => result.Added
                .Where(operation => operation.Kind == ScriptureSourceOperationKinds.SetPath && SourcePathCheck.CanStrand(operation))
                .Select(operation => (Index: index, Item: operation.Target!.Value.ToGuid())))
            .ToArray();
        if (clears.Length == 0) return machineLocal;
        var after = SourcePathCheck.After(SourcePathCheck.Items(cache), results.SelectMany(result => result.Added));
        var needed = clears.Where(clear => after.TryGetValue(clear.Item, out var entry) && entry.LacksRequiredPath())
            .GroupBy(clear => LabelFor(after[clear.Item].Id, clear.Item), StringComparer.OrdinalIgnoreCase)
            .Select(group => new ComposeAdvisory(ComposeAdvisoryCodes.SourcePathNeeded,
                $"The Source '{group.Key}' is still Active and now has no path, so Finalize will refuse this Draft. " +
                $"{SourcePathWaysOut} in the same Draft.", [.. group.Select(clear => clear.Index).Distinct()]))
            .ToArray();
        return [.. machineLocal, .. needed];
    }

    private static string LabelFor(string id, Guid itemGuid) =>
        id.Length > 0 ? id : CanonicalId.FromGuid(itemGuid).Value;
}
