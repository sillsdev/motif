using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>The closed request carried by a queued Dry Run. It names stored Proposal content and carries none.</summary>
public sealed record DryRunJobInput(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("proposal")] ProposalRevisionReference Proposal,
    [property: JsonPropertyName("prerequisites")] IReadOnlyList<ProposalRevisionReference> Prerequisites,
    [property: JsonPropertyName("sourceBaseline")] DryRunSourceBinding? SourceBaseline)
{
    public const int CurrentSchemaVersion = 2;

    private const string Incomplete = "This Dry Run job lacks its source or Proposal evidence. Queue it again.";

    /// <summary>True when the Dry Run was queued foreground-only: nothing commits after it returns.</summary>
    [JsonPropertyName("noBackground")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoBackground { get; init; }

    public static DryRunJobInput Parse(string inputJson) => Read(inputJson, verifySource: true);

    /// <summary>
    /// Reads the request without hashing the Baseline file its source names. A status or identity read of a
    /// queued or running Dry Run must use this: the runner opens that file exclusively, and a read of it from the
    /// waiting command fails the command, or makes the runner's own open fail.
    /// </summary>
    public static DryRunJobInput ParseWithoutSourceCheck(string inputJson) => Read(inputJson, verifySource: false);

    private static DryRunJobInput Read(string inputJson, bool verifySource)
    {
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            if (!HasCurrentSchema(document.RootElement))
                throw new InvalidDataException("This Dry Run was queued by another Motif build. Queue it again.");
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                document.RootElement.EnumerateObject().Any(property => property.Name is not
                    ("schemaVersion" or "proposal" or "prerequisites" or "sourceBaseline" or "noBackground")))
                throw new InvalidDataException("The Dry Run job input contains unsupported fields.");
            var input = JsonSerializer.Deserialize<DryRunJobInput>(inputJson, MotifJson.CreateOptions())
                ?? throw new InvalidDataException("The Dry Run job input is empty.");
            input.Validate(verifySource);
            return input;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(Incomplete, exception);
        }
    }

    internal static bool HasCurrentSchema(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty("schemaVersion", out var version) &&
        version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) &&
        number == CurrentSchemaVersion;

    public void Validate() => Validate(verifySource: true);

    private void Validate(bool verifySource)
    {
        if (SchemaVersion != CurrentSchemaVersion || !Named(Proposal) || Prerequisites is null)
            throw new InvalidDataException(Incomplete);
        var ids = new HashSet<string>(StringComparer.Ordinal) { Proposal.ProposalId };
        foreach (var prerequisite in Prerequisites)
        {
            if (!Named(prerequisite) || !ids.Add(prerequisite.ProposalId))
                throw new InvalidDataException("The prerequisite closure is incomplete or repeats a Proposal.");
        }
        if (verifySource) SourceBaseline?.Validate();
    }

    private static bool Named(ProposalRevisionReference? reference) => reference is not null &&
        !string.IsNullOrWhiteSpace(reference.ProposalId) && !string.IsNullOrWhiteSpace(reference.IntentDigest) &&
        !string.IsNullOrWhiteSpace(reference.ContentSha256);

    /// <summary>Reads the named Proposal and prerequisites from the store.</summary>
    /// <exception cref="ProposalRevisionUnavailableException">The store no longer holds that content.</exception>
    public DryRunContent Load(IProposalRepository proposals) =>
        new(Proposal.Load(proposals), Prerequisites.Select(item => item.Load(proposals)).ToArray());
}

/// <summary>The exact Proposal content a Dry Run measures, held in memory only.</summary>
public sealed record DryRunContent(FrozenProposalRevision Proposal,
    IReadOnlyList<FrozenProposalRevision> Prerequisites)
{
    public PrerequisiteExecutionPlan BuildExecutionPlan(IReadOnlyCollection<Guid> appliedProposalIds)
    {
        var requested = Proposal.Validate();
        var frozen = Prerequisites.Select(item => item.Validate()).ToArray();
        return PrerequisiteExecutionPlan.CreateFromFrozen(requested, frozen, appliedProposalIds);
    }
}
