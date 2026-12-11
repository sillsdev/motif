using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>Turns the <c>at</c> and <c>vs</c> states of a corpus forms request into the grammar files and what-if inputs the query reads.</summary>
internal sealed class CorpusStates : IDisposable
{
    private static readonly QueryStateKind[] AtKinds =
        [QueryStateKind.Baseline, QueryStateKind.Proposal, QueryStateKind.Draft, QueryStateKind.Trial, QueryStateKind.File, QueryStateKind.Retire];
    private static readonly QueryStateKind[] VsKinds = [QueryStateKind.Baseline, QueryStateKind.Proposal, QueryStateKind.Trial, QueryStateKind.File];
    private static readonly QueryStateKind[] VsKindsWithApproved = [.. VsKinds, QueryStateKind.Approved];
    private static readonly QueryStateKind[] VsKindsWithExport = [.. VsKindsWithApproved, QueryStateKind.Export];
    private const string CorpusNext = "motif query words --in corpus:<words> --at <proposalId> --vs baseline --project <fwdata> --where '<expression>'";

    /// <summary>One resolved state: the grammar file to parse with, and the what-if inputs of a <c>draft:</c> or <c>retire:</c> state.</summary>
    /// <param name="State">The state as asked.</param>
    /// <param name="Path">The grammar's project file.</param>
    /// <param name="Draft">The Draft or Proposal a <c>draft:</c> state names; null otherwise.</param>
    /// <param name="Retire">The ids a <c>retire:</c> state names; null otherwise.</param>
    internal sealed record StateSide(QueryState State, string Path, string? Draft, IReadOnlyList<string>? Retire);

    private sealed record GrammarRead(string Path, string? Draft, IReadOnlyList<string>? Retire);

    private readonly List<IDisposable> _owners = [];
    private readonly string? _projectPath;
    private readonly string _next;

    private CorpusStates(CorpusFormsRequest request, string? projectPath, string next)
    {
        Request = request;
        _projectPath = projectPath;
        _next = next;
    }

    /// <summary>The request with the grammar files filled in; the same request when neither state was given.</summary>
    internal CorpusFormsRequest Request { get; private set; }

    /// <summary>The <c>--at</c> state, resolved; null when not given.</summary>
    internal StateSide? At { get; private set; }

    /// <summary>The <c>--vs</c> state, resolved; null when not given.</summary>
    internal StateSide? Vs { get; private set; }

    /// <summary>The approved-readings file an <c>approved:</c> <c>--vs</c> names; null otherwise.</summary>
    internal string? ApprovedPath { get; private set; }

    /// <summary>The words export an <c>export:</c> <c>--vs</c> names; null otherwise.</summary>
    internal string? ExportPath { get; private set; }

    /// <summary>How each given state was read; empty when neither was given.</summary>
    internal List<CorpusStateNote> Notes { get; } = [];

    /// <summary>The Trial whose frozen copy a state read, by flag; null for a state that read no Trial.</summary>
    internal Dictionary<string, string> TrialIds { get; } = new(StringComparer.Ordinal);

    /// <summary>The notes that name a scratch build, whose parse index cost is told once it is known.</summary>
    internal bool HasScratch => Notes.Any(TellsCost);

    /// <summary>True for a note whose --at state has its corpus parse index built when none is stored: a scratch build and the Baseline.</summary>
    internal static bool TellsCost(CorpusStateNote note) => note.Label == "scratch" || note.Label == "exact" && note.State == "baseline" && note.Flag == "at";

    internal static CommandOutcome<CorpusStates> Resolve(CorpusFormsRequest request, CancellationToken cancellationToken)
    {
        if (request.At is null && request.Vs is null) return CommandOutcome<CorpusStates>.Success(new CorpusStates(request, request.ProjectPath, CorpusNext));
        if (request.GrammarPath is not null || request.BaselineGrammarPath is not null || request.WhatIfDraft is not null ||
            request.WhatIfRetire is not null)
            return Invalid(CorpusNext, "--at and --vs name the grammar states; the request already carries a grammar of its own.");
        var resolved = Resolve(request.ProjectPath, request.At, request.Vs, CorpusNext, cancellationToken, request, allowApproved: request.ApprovedVs, allowExport: request.ExportVs);
        if (!resolved.Succeeded) return resolved;
        var states = resolved.Value!;
        states.Request = request with
        {
            GrammarPath = states.At?.Path, BaselineGrammarPath = states.Vs?.Path, WhatIfDraft = states.At?.Draft, WhatIfRetire = states.At?.Retire,
            Approved = states.ApprovedPath ?? request.Approved,
            BaselineExportPath = states.ExportPath,
        };
        return resolved;
    }

    /// <summary>Resolves <c>--at</c> and <c>--vs</c> for any query over the project's grammars; <c>query forms</c> and <c>corpus forms</c> both read their states here.</summary>
    internal static CommandOutcome<CorpusStates> Resolve(string? projectPath, string? atText, string? vsText, string next,
        CancellationToken cancellationToken, CorpusFormsRequest? request = null, bool allowApproved = false, bool allowExport = false)
    {
        var checkedStates = ParseStates(atText, vsText, next, allowApproved, allowExport);
        if (checkedStates.Refusal is not null) return CommandOutcome<CorpusStates>.Refused(checkedStates.Refusal);
        var (at, vs) = (checkedStates.At, checkedStates.Vs);
        var states = new CorpusStates(request!, projectPath, next);
        try
        {
            var outcome = states.Read(at, vs, cancellationToken);
            if (!outcome.Succeeded) { states.Dispose(); return CommandOutcome<CorpusStates>.Refused(outcome.Refusal!); }
            return CommandOutcome<CorpusStates>.Success(states);
        }
        catch
        {
            states.Dispose();
            throw;
        }
    }

    private sealed record ParsedStates(QueryState? At, QueryState? Vs, Refusal? Refusal);

    /// <summary>Reads and cross-checks the <c>--at</c> and <c>--vs</c> texts without touching the project.</summary>
    private static ParsedStates ParseStates(string? atText, string? vsText, string next, bool allowApproved, bool allowExport = false)
    {
        QueryState? at = null;
        QueryState? vs = null;
        Refusal? refusal = null;
        if (atText is not null && !QueryState.TryParse("at", atText, AtKinds, next, out at, out refusal) ||
            vsText is not null && !QueryState.TryParse("vs", vsText, allowExport ? VsKindsWithExport : allowApproved ? VsKindsWithApproved : VsKinds, next, out vs, out refusal))
            return new ParsedStates(null, null, refusal);
        if (vs is not null && at is null) return new ParsedStates(null, null, InvalidRefusal(next, "--vs compares with --at; give --at too."));
        if (vs is not null && at!.Kind is QueryStateKind.Draft or QueryStateKind.Retire)
            return new ParsedStates(null, null, InvalidRefusal(next, "A draft: or retire: state is an estimate over one grammar and has nothing to compare with --vs."));
        if (vs is { Kind: QueryStateKind.Approved } && at!.Kind is not (QueryStateKind.Baseline or QueryStateKind.Proposal or QueryStateKind.Trial or QueryStateKind.File))
            return new ParsedStates(null, null, InvalidRefusal(next, "--vs approved: compares the parse at --at with approved readings; --at names a grammar state."));
        if (vs is { Kind: QueryStateKind.Export } && at!.Kind is not (QueryStateKind.Baseline or QueryStateKind.Proposal or QueryStateKind.Trial or QueryStateKind.File))
            return new ParsedStates(null, null, InvalidRefusal(next, "--vs export: compares the parse at --at with an export; --at names a grammar state."));
        return new ParsedStates(at, vs, null);
    }

    private static Refusal InvalidRefusal(string next, string message) =>
        new(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument, message,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["next"] = next });

    /// <summary>
    /// The request as the query reads it once its states resolve, with placeholder grammar paths and no file or project read: what a
    /// validation that must run before any grammar is built can check. Null refusal and the request itself when neither state was given.
    /// </summary>
    internal static CommandOutcome<CorpusFormsRequest> Preview(CorpusFormsRequest request)
    {
        if (request.At is null && request.Vs is null) return CommandOutcome<CorpusFormsRequest>.Success(request);
        if (request.GrammarPath is not null || request.BaselineGrammarPath is not null || request.WhatIfDraft is not null || request.WhatIfRetire is not null)
            return CommandOutcome<CorpusFormsRequest>.Refused(InvalidRefusal(CorpusNext, "--at and --vs name the grammar states; the request already carries a grammar of its own."));
        var parsed = ParseStates(request.At, request.Vs, CorpusNext, request.ApprovedVs, request.ExportVs);
        if (parsed.Refusal is not null) return CommandOutcome<CorpusFormsRequest>.Refused(parsed.Refusal);
        var (at, vs) = (parsed.At, parsed.Vs);
        return CommandOutcome<CorpusFormsRequest>.Success(request with
        {
            GrammarPath = at is null ? null : "(--at resolved after validation)",
            BaselineGrammarPath = vs is null or { Kind: QueryStateKind.Approved or QueryStateKind.Export } ? null : "(--vs resolved after validation)",
            BaselineExportPath = vs is { Kind: QueryStateKind.Export } ? vs.Value : null,
            WhatIfDraft = at is { Kind: QueryStateKind.Draft } ? at.Value : null,
            WhatIfRetire = at is { Kind: QueryStateKind.Retire } ? at.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null,
            Approved = vs is { Kind: QueryStateKind.Approved } ? vs.Value : request.Approved,
        });
    }

    private static CommandOutcome<CorpusStates> Invalid(string next, string message) =>
        CommandOutcome<CorpusStates>.Refused(new Refusal(RefusalCodes.QueryStateInvalid, FailureReason.InvalidArgument, message,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["next"] = next }));

    private CommandOutcome<CorpusStates> Read(QueryState? at, QueryState? vs, CancellationToken cancellationToken)
    {
        string? atGrammar = null, vsGrammar = null, draft = null;
        IReadOnlyList<string>? retire = null;
        if (at is not null)
        {
            var read = Grammar("at", at, cancellationToken);
            if (!read.Succeeded) return CommandOutcome<CorpusStates>.Refused(read.Refusal!);
            (atGrammar, draft, retire) = (read.Value!.Path, read.Value.Draft, read.Value.Retire);
            At = new StateSide(at, atGrammar, draft, retire);
        }
        if (vs is { Kind: QueryStateKind.Approved }) ApprovedPath = vs.Value;
        else if (vs is { Kind: QueryStateKind.Export }) ExportPath = vs.Value;
        else if (vs is not null)
        {
            var read = Grammar("vs", vs, cancellationToken);
            if (!read.Succeeded) return CommandOutcome<CorpusStates>.Refused(read.Refusal!);
            vsGrammar = read.Value!.Path;
            Vs = new StateSide(vs, vsGrammar, null, null);
        }
        return CommandOutcome<CorpusStates>.Success(this);
    }

    private CommandOutcome<GrammarRead> Grammar(string flag, QueryState state,
        CancellationToken cancellationToken)
    {
        if (state.Kind == QueryStateKind.File)
        {
            if (!File.Exists(state.Value))
                return Fail(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused, $"--{flag} {state} names a file that does not exist.",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["next"] = $"motif query forms --{flag} file:<fwdata> (the path of an existing .fwdata file)" }));
            Notes.Add(new CorpusStateNote(flag, state.ToString(), "exact", null));
            return Ok(state.Value);
        }
        if (string.IsNullOrWhiteSpace(_projectPath))
            return Fail(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                $"--{flag} {state} reads the project's Baseline, Proposals and Trials; give --project <fwdata>, or name a grammar file with {flag} file:<fwdata>."));
        var outcome = ProjectStoreCommand.ReadExisting(_projectPath,
            CommandOutcome<GrammarRead>.Refused(new Refusal(RefusalCodes.QueryStateUnavailable,
                FailureReason.Refused, "The project has no Motif store, so there is no Baseline, Proposal or Trial to read.")),
            (database, project) => ReadStored(flag, state, database, project, cancellationToken));
        return outcome;
    }

    private CommandOutcome<GrammarRead> ReadStored(string flag, QueryState state,
        MotifDatabase database, ProjectLocator project, CancellationToken cancellationToken)
    {
        var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        switch (state.Kind)
        {
            case QueryStateKind.Trial:
            {
                var copy = TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(state.Value));
                if (copy is null)
                    return Fail(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                        $"Trial {state.Value} kept no copy: it was cleared, or never ran. Run the Trial again to bring its details back."));
                Notes.Add(new CorpusStateNote(flag, state.ToString(), "trial-copy", "the Trial's frozen copy"));
                TrialIds[flag] = state.Value;
                return Ok(copy);
            }
            case QueryStateKind.Proposal:
            {
                if (!CanonicalId.TryParse(state.Value, out _, out _))
                    return Fail(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                        $"'{state.Value}' is not a Proposal id; --{flag} takes baseline, a Proposal id, trial:<jobId>, file:<fwdata>, draft:<name> or retire:<ids>."));
                var traced = TracedGrammar.Resolve(database, project, state.Value, cancellationToken);
                if (!traced.Succeeded) return Fail(traced.Refusal!);
                _owners.Add(traced.Value!);
                var scratch = traced.Value!.TrialJobId is null;
                if (!scratch) TrialIds[flag] = traced.Value.TrialJobId!;
                Notes.Add(new CorpusStateNote(flag, state.ToString(), scratch ? "scratch" : "trial-copy", scratch
                    ? "a scratch build of the Proposal on a copy of the Baseline; its corpus parse index is built, not read from a Trial"
                    : $"the current Trial copy of Trial {traced.Value.TrialJobId}"));
                return Ok(traced.Value.FwDataPath);
            }
        }
        if (baseline is null)
            return Fail(new Refusal(RefusalCodes.QueryStateUnavailable, FailureReason.Refused,
                BaselineAdvice.Missing("The project has no current Baseline.", project.FullFwDataPath)));
        switch (state.Kind)
        {
            case QueryStateKind.Draft:
                Notes.Add(new CorpusStateNote(flag, state.ToString(), "estimate", "the Baseline's corpus parse followed through the Draft's operations; no grammar is built"));
                return Ok(baseline.FwDataPath, draft: state.Value);
            case QueryStateKind.Retire:
                Notes.Add(new CorpusStateNote(flag, state.ToString(), "estimate", "the Baseline's corpus parse without the retired objects; no grammar is built"));
                return Ok(baseline.FwDataPath, retire: state.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            default:
                Notes.Add(new CorpusStateNote(flag, state.ToString(), "exact", flag == "at" ? "the Baseline's grammar; its corpus parse index is built when none is stored, never left blank" : null));
                return Ok(baseline.FwDataPath);
        }
    }

    private static CommandOutcome<GrammarRead> Ok(string grammar, string? draft = null,
        IReadOnlyList<string>? retire = null) => CommandOutcome<GrammarRead>.Success(new GrammarRead(grammar, draft, retire));

    private static CommandOutcome<GrammarRead> Fail(Refusal refusal) =>
        CommandOutcome<GrammarRead>.Refused(refusal);

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var owner in _owners) owner.Dispose();
        _owners.Clear();
    }
}
