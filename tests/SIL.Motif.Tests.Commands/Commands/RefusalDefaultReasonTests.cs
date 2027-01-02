using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Generator;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A spec's <see cref="RefusalSpec.DefaultReason"/> is read back from the source: every refusal construction that
/// names a registered code beside a <see cref="FailureReason"/>, directly or through a helper that hard-codes one,
/// must agree with it. The scan is textual, so it is a floor under the registry, not a proof.
/// </summary>
public sealed class RefusalDefaultReasonTests
{
    // Codes whose call sites differ: the spec holds the most common reason, and each split is named here.
    private const string PerSite = "the reason follows the check that failed at each site; the spec holds the most common";

    private static readonly Dictionary<string, (string Reasons, string Why)> Split = new(StringComparer.Ordinal)
    {
        ["baseline.text-words-unreadable"] = ("Refused+StoreInconsistent", PerSite),
        ["evidence.guide-unresolved"] = ("InvalidArgument+NotFound", PerSite),
        ["issue.close-outcome-required"] = ("InvalidArgument+Refused", PerSite),
        ["issue.interpretation-required"] = ("InvalidArgument+Refused", PerSite),
        ["issue.invalid"] = ("InvalidArgument+Refused", PerSite),
        ["issue.not-found"] = ("InvalidArgument+NotFound", PerSite),
        ["issue.value-has-line-break"] = ("InvalidArgument+Refused", PerSite),
        ["draft.invalid"] = ("InvalidArgument+Refused", PerSite),
        ["operation.invalid-dependency"] = ("InvalidArgument+Refused", PerSite),
        ["operation.invalid-id"] = ("InvalidArgument+Refused", PerSite),
        ["parsimony.invalid-assessment"] = ("InvalidArgument+Refused", PerSite),
        ["parsimony.result-invalid"] = ("Refused+StoreInconsistent", PerSite),
        ["project.not-found"] = ("InvalidArgument+NotFound", PerSite),
        ["project.store-io"] = ("Busy+Refused", "Busy when SQLite reports the storage unavailable, Refused when Motif cannot delete its file"),
        ["proposal.inconsistent"] = ("Refused+StoreInconsistent", PerSite),
        ["proposal.not-found"] = ("NotFound+Refused", PerSite),
        ["report.assessment-not-found"] = ("InvalidArgument+NotFound", PerSite),
        ["selection.empty"] = ("InvalidArgument+Refused", PerSite),
        ["stats.no-assessment"] = ("InvalidArgument+NotFound", PerSite),
    };

    private const string HandAnalysisContract = "the hand-analysis contract supplies the refusal reason";

    // Codes whose reason the scan cannot resolve from a refusal construction.
    private static readonly Dictionary<string, string> NotDeterminable = new(StringComparer.Ordinal)
    {
        ["cli.mcp-client-unknown"] = "reason not determinable statically: McpInstallCommand.Refuse takes the reason as a parameter",
        ["cli.mcp-client-unavailable"] = "reason not determinable statically: McpInstallCommand.Refuse takes the reason as a parameter",
        ["cli.mcp-config-unreadable"] = "reason not determinable statically: McpInstallCommand.Refuse takes the reason as a parameter",
        ["cli.mcp-install-failed"] = "reason not determinable statically: McpInstallCommand.Refuse takes the reason as a parameter",
        ["cli.unexpected"] = "reason not determinable statically: chosen by UnexpectedFailure.ReasonFor",
        ["report.over-budget"] = "reason not determinable statically: ReadWhole.Within refuses Refused for the code its caller passes",
        ["rewrite-lexeme-form.choose-one"] = "reason not determinable statically: RewriteLexemeFormRefusalException always carries InvalidArgument",
        ["rewrite-lexeme-form.pattern-invalid"] = "reason not determinable statically: RewriteLexemeFormRefusalException always carries InvalidArgument",
        ["rewrite-lexeme-form.pattern-timeout"] = "reason not determinable statically: RewriteLexemeFormRefusalException always carries InvalidArgument",
        ["rewrite-lexeme-form.where-invalid"] = "reason not determinable statically: RewriteLexemeFormRefusalException always carries InvalidArgument",
        ["rewrite-lexeme-form.pattern-matches-nothing"] = "reason not determinable statically: RewriteLexemeFormRefusalException always carries InvalidArgument",
        ["rewrite-lexeme-form.empty-form"] = "reason not determinable statically: RewriteLexemeFormRefusalException always carries InvalidArgument",
        ["edit-part-of-speech-parent.cycle"] = "reason not determinable statically: CategoryEditRefusalException always carries InvalidArgument",
        ["edit-part-of-speech-parent.same-parent"] = "reason not determinable statically: CategoryEditRefusalException always carries InvalidArgument",
        ["set-stem-part-of-speech-by-query.needs-condition"] = "reason not determinable statically: CategoryEditRefusalException always carries InvalidArgument",
        ["set-stem-part-of-speech-by-query.matches-nothing"] = "reason not determinable statically: CategoryEditRefusalException always carries InvalidArgument",
        ["set-stem-part-of-speech-by-query.already-there"] = "reason not determinable statically: CategoryEditRefusalException always carries InvalidArgument",
        ["set-stem-part-of-speech-by-query.count-differs"] = "reason not determinable statically: CategoryEditRefusalException always carries InvalidArgument",
        ["draft.foreach-targets-file-unavailable"] = "reason not determinable statically: chosen from the expansion problem code in ProposalCommands.PreflightRefusal",
        ["draft.foreach-empty"] = "reason not determinable statically: chosen from the expansion problem code in ProposalCommands.PreflightRefusal",
        ["draft.foreach-nested"] = "reason not determinable statically: chosen from the expansion problem code in ProposalCommands.PreflightRefusal",
        ["draft.foreach-placeholder-without-foreach"] = "reason not determinable statically: chosen from the expansion problem code in ProposalCommands.PreflightRefusal",
        ["draft.foreach-target-unresolved"] = "reason not determinable statically: chosen from the expansion problem code in ProposalCommands.PreflightRefusal",
        ["draft.foreach-unknown-placeholder"] = "reason not determinable statically: chosen from the expansion problem code in ProposalCommands.PreflightRefusal",
        ["explain.input-refused"] = "reason not determinable statically: chosen from the parser execution refusal in WhyNotQuery.Shape",
        ["coverage.empty-file"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.bad-header"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.wrong-field-count"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.empty-word"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.empty-grammar-revision"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.bad-tokens"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.bad-state"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.not-utf8"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.bad-expected-readings"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.row-count-mismatch"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.token-sum-mismatch"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.digest-mismatch"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.sidecar-missing"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.sidecar-invalid-json"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.sidecar-duplicate-key"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.sidecar-missing-key"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.sidecar-invalid-value"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["coverage.frequency-malformed"] = "reason not determinable statically: chosen from the ledger refusal code in CoverageCommands.CodeFor",
        ["assess.parser-killed"] = "reason not determinable statically: selected from a typed parser outcome in ParserExecutionRefusal",
        ["assess.parser-memory-limit"] = "retained code for persisted parser-memory-limit interruptions",
        ["assess.unavailable"] = "reason not determinable statically: passed through the Trial admission helper and recorded by the Worker",
        ["agent.built-in"] = "reason not determinable statically: an operation failure raised in the runner with the code leading its message, which carries no FailureReason",
        ["agent.human"] = "reason not determinable statically: an operation failure raised in the runner with the code leading its message, which carries no FailureReason",
        ["agent.human-name"] = "reason not determinable statically: an operation failure raised in the runner with the code leading its message, which carries no FailureReason",
        ["issue.cycle"] = "reason not determinable statically: MotifIssueWriteException carries the code chosen at each write site and the command maps it to a reason",
        ["issue.data-malformed"] = "reason not determinable statically: MotifIssueWriteException carries the code chosen at each write site and the command maps it to a reason",
        ["issue.number-taken"] = "reason not determinable statically: MotifIssueWriteException carries the code chosen at each write site and the command maps it to a reason",
        ["issue.parent-open-child"] = "reason not determinable statically: MotifIssueWriteException carries the code chosen at each write site and the command maps it to a reason",
        ["issue.schema-missing"] = "reason not determinable statically: MotifIssueWriteException carries the code chosen at each write site and the command maps it to a reason",
        ["agent.identity-conflict"] = "reason not determinable statically: an operation failure raised in the runner with the code leading its message, which carries no FailureReason",
        ["agent.version-conflict"] = "reason not determinable statically: an operation failure raised in the runner with the code leading its message, which carries no FailureReason",
        ["record-import.change-refused"] = "reason not determinable statically: it is only the code of a listed row in RecordImportRefusal, never a refused outcome, and always reports Refused",
        ["id.invalid"] = "reason not determinable statically: it is the code of one id convert item inside a successful report, never a refused outcome, and the command exits with the invalid-argument code",
        ["record-import.create-shape"] = "reason not determinable statically: the code is chosen from a refusal kind or a lowering site and always reports Refused",
        ["record-import.field-uncovered"] = "reason not determinable statically: RecordLoweringRefusal carries the code chosen at each lowering site and always reports Refused",
        ["record-import.not-executable"] = "reason not determinable statically: RecordLoweringRefusal carries the code chosen at each lowering site and always reports Refused",
        ["record-import.shape-unsupported"] = "reason not determinable statically: RecordLoweringRefusal carries the code chosen at each lowering site and always reports Refused",
        ["record-import.value-stale"] = "reason not determinable statically: RecordLoweringRefusal carries the code chosen at each lowering site and always reports Refused",
        ["fs-notation.syntax"] = "reason not determinable statically: RecordLoweringRefusal carries the code a FeatureStructureNotationException names and always reports Refused",
        ["fs-notation.unknown-feature"] = "reason not determinable statically: RecordLoweringRefusal carries the code a FeatureStructureNotationException names and always reports Refused",
        ["fs-notation.unknown-value"] = "reason not determinable statically: RecordLoweringRefusal carries the code a FeatureStructureNotationException names and always reports Refused",
        ["fs-notation.ambiguous-label"] = "reason not determinable statically: RecordLoweringRefusal carries the code a FeatureStructureNotationException names and always reports Refused",
        ["fs-notation.repeated-feature"] = "reason not determinable statically: RecordLoweringRefusal carries the code a FeatureStructureNotationException names and always reports Refused",
        ["fs-notation.unsupported-feature"] = "reason not determinable statically: RecordLoweringRefusal carries the code a FeatureStructureNotationException names and always reports Refused",
        ["fs-notation.unrenderable"] = "reason not determinable statically: RecordLoweringRefusal carries the code a FeatureStructureNotationException names and always reports Refused",
        ["rule-notation.syntax"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.bad-repeat"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.unknown-phoneme"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.unknown-natural-class"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.ambiguous-label"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.alpha-mismatch"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.index-out-of-range"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.dangling-index"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.context-not-allowed"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.limit-exceeded"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.unsupported-class"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["rule-notation.read-only"] = "reason not determinable statically: RecordLoweringRefusal carries the code chosen at the lowering site and always reports Refused",
        ["rule-notation.shared-class"] = "reason not determinable statically: RecordLoweringRefusal carries the code chosen at the lowering site and always reports Refused",
        ["rule-notation.context-has-data"] = "reason not determinable statically: RecordLoweringRefusal carries the code chosen at the lowering site and always reports Refused",
        ["rule-notation.unrenderable"] = "reason not determinable statically: RecordLoweringRefusal carries the code a RuleNotationException names and always reports Refused",
        ["evidence.missing"] = "reason not determinable statically: an operation failure raised in the runner with the code leading its message, which carries no FailureReason",
        ["evidence.wrong-target"] = "reason not determinable statically: an operation failure raised in the runner with the code leading its message, which carries no FailureReason",
        ["hand-analysis.ambiguous-wordform"] = HandAnalysisContract,
        ["hand-analysis.busy"] = "contract code for an annotation mutation lease outcome, outside identity resolution",
        ["hand-analysis.disapproved"] = "contract code for an annotation Opinion conflict, outside identity resolution",
        ["hand-analysis.deletion-plan-mismatch"] = HandAnalysisContract,
        ["hand-analysis.invalid-buffer"] = HandAnalysisContract,
        ["hand-analysis.invalid-link"] = HandAnalysisContract,
        ["hand-analysis.referenced"] = HandAnalysisContract,
        ["hand-analysis.stale"] = HandAnalysisContract,
        ["hand-analysis.stale-read-set"] = HandAnalysisContract,
        ["hand-analysis.unsupported-operation"] = HandAnalysisContract,
        ["hand-analysis.outcome-unknown"] = "contract code for an annotation persistence outcome, outside identity resolution",
        ["hand-analysis.request-id-reused"] = "contract code for an annotation idempotency outcome, outside identity resolution",
        ["hand-analysis.store-unavailable"] = "contract code for an annotation Home availability outcome, outside identity resolution",
        ["reference.unknown"] = "reason not determinable statically: ReferenceFieldRefusal carries Refused for each code",
        ["reference.wrong-class"] = "reason not determinable statically: ReferenceFieldRefusal carries Refused for each code",
        ["reference.wrong-list"] = "reason not determinable statically: ReferenceFieldRefusal carries Refused for each code",
        ["custom-field.missing"] = "reason not determinable statically: CustomFieldRefusal carries Refused for each code",
        ["custom-field.not-custom"] = "reason not determinable statically: CustomFieldRefusal carries Refused for each code",
        ["custom-field.writing-system"] = "reason not determinable statically: CustomFieldRefusal carries Refused for each code",
        ["custom-field.wrong-class"] = "reason not determinable statically: ReferenceFieldRefusal carries Refused for each code",
        ["custom-field.wrong-list"] = "reason not determinable statically: ReferenceFieldRefusal carries Refused for each code",
        ["custom-field.wrong-type"] = "reason not determinable statically: CustomFieldRefusal carries Refused for each code",
        ["guide.record-moved"] = "reason not determinable statically: GdrMarkdownRefusal carries Refused for each code",
        ["guide.move-cycle"] = "reason not determinable statically: GdrSectionRefusal defaults to InvalidArgument for each code",
        ["guide.move-position"] = "reason not determinable statically: GdrSectionRefusal defaults to InvalidArgument for each code",
        ["command.autonomous-required"] = "reason not determinable statically: chosen by the caller of the availability facts, not where the code is spelled",
        ["command.developer-commands-required"] = "reason not determinable statically: chosen by the caller of the availability facts, not where the code is spelled",
        ["machine-store.inconsistent"] = "reason not determinable statically: a window problem report, which carries no FailureReason",
        ["parsimony.automatic-failed"] = "retained public code has no current refusal construction",
        ["preferences.refused"] = "reason not determinable statically: a window preference problem, which carries no FailureReason",
        ["preferences.unavailable"] = "reason not determinable statically: a window preference problem, which carries no FailureReason",
        ["project.tag-invalid"] = "reason not determinable statically: code and reason are selected from ProjectTagProblem",
        ["project.tag-taken"] = "reason not determinable statically: code and reason are selected from ProjectTagProblem",
        ["store.relocate-identity-unproven"] = "reason not determinable statically: raised as StoreRelocationRefusedException, whose catch reports Refused for each code",
        ["project.refused"] = "reason not determinable statically: the reason is computed from the exception by ReasonFor",
        ["clitic-attachment.invalid-category"] = "reason not determinable statically: CliticAttachmentRefusal carries Refused for each code",
        ["clitic-attachment.not-clitic"] = "reason not determinable statically: CliticAttachmentRefusal carries Refused for each code",
        ["clitic-attachment.stale-source"] = "reason not determinable statically: CliticAttachmentRefusal carries Refused for each code",
        ["adhoc-prohibition.invalid-morpheme"] = "reason not determinable statically: the ad hoc prohibition checks carry Refused for each code",
        ["adhoc-prohibition.invalid-allomorph"] = "reason not determinable statically: the ad hoc prohibition checks carry Refused for each code",
        ["adhoc-prohibition.duplicate"] = "reason not determinable statically: the ad hoc prohibition checks carry Refused for each code",
        ["adhoc-prohibition.no-morphology-data"] = "reason not determinable statically: the ad hoc prohibition checks carry Refused for each code",
        ["adhoc-prohibition.stale"] = "reason not determinable statically: the ad hoc prohibition checks carry Refused for each code",
        ["compound-rule.invalid-category"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["compound-rule.duplicate"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["compound-rule.invalid-exception-feature"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["compound-rule.invalid-inflection-class"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["compound-rule.invalid-max-apps"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["compound-rule.max-apps-exocentric"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["compound-rule.max-apps-stale"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["max-roots.invalid-count"] = "reason not determinable statically: MaxRootsRefusal carries Refused for each code",
        ["max-roots.stale"] = "reason not determinable statically: MaxRootsRefusal carries Refused for each code",
        ["del-reapps.invalid-count"] = "reason not determinable statically: DelReappsRefusal carries Refused for each code",
        ["del-reapps.stale"] = "reason not determinable statically: DelReappsRefusal carries Refused for each code",
        ["catalog-source-id.invalid-target"] = "reason not determinable statically: CatalogSourceIdRefusal carries InvalidArgument for each code",
        ["affix-max-apps.invalid-count"] = "reason not determinable statically: AffixMaxAppsRefusal carries Refused for each code",
        ["affix-max-apps.not-affix-msa"] = "reason not determinable statically: AffixMaxAppsRefusal carries Refused for each code",
        ["affix-max-apps.stale"] = "reason not determinable statically: AffixMaxAppsRefusal carries Refused for each code",
        ["compound-rule.no-morphology-data"] = "reason not determinable statically: CompoundRuleRefusal carries Refused for each code",
        ["variant.invalid-entry"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.already-linked"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.cycle"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.invalid-component"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.invalid-reference"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.invalid-type"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.stale-reference"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.self-link"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["variant.unlink-leaves-senseless"] = "reason not determinable statically: the variant link helper carries Refused for each code",
        ["lexical-relation.already-exists"] = "reason not determinable statically: LexicalRelationRefusalException carries Refused for each code",
        ["lexical-relation.incompatible-target"] = "reason not determinable statically: LexicalRelationRefusalException carries Refused for each code",
        ["lexical-relation.invalid-target"] = "reason not determinable statically: LexicalRelationRefusalException carries Refused for each code",
        ["lexical-relation.invalid-type"] = "reason not determinable statically: LexicalRelationRefusalException carries Refused for each code",
        ["lexical-relation.not-found"] = "reason not determinable statically: LexicalRelationRefusalException carries Refused for each code",
        ["lexical-relation.self-link"] = "reason not determinable statically: LexicalRelationRefusalException carries Refused for each code",
        ["lexical-relation.stale"] = "reason not determinable statically: LexicalRelationRefusalException carries Refused for each code",
        ["inflection.affix-outside-stem-name"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.affix-conflicts-with-stem"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.allomorph-without-entry"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.entry-without-stem-category"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.feature-conflict"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.repeated-allomorph"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.repeated-feature"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.stem-name-conflict"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.stem-name-changed"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.slot-copy-source-wrong-category"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.stem-name-in-use"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.stem-name-region-invalid"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["ws.set-default.code-collision"] = "reason not determinable statically: SetDefaultVernacularRefusal carries Refused for each code",
        ["ws.set-default.phoneme-no-code"] = "reason not determinable statically: SetDefaultVernacularRefusal carries Refused for each code",
        ["inflection.stem-name-on-affix"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.stem-name-wrong-category"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.unknown-affix-msa"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.unknown-allomorph"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.unknown-category"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.unknown-feature"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.unknown-feature-value"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["inflection.unknown-stem-name"] = "reason not determinable statically: InflectionReferenceRefusal carries Refused for each code",
        ["assess.unavailable"] = "reason not determinable statically: a Worker records this code on an interrupted review, not a refusal",
        [RefusalCodes.QueryDraftOperationNeedsTrial] = "reason not determinable statically: the code is set on one operation row of the what-if-draft report, not on a refused command",
    };

    private static readonly Regex CodeToken = new(
        "\"(?<lit>[a-z][a-z-]*(?:\\.[a-z0-9-]+)+)\"|\\b(?:\\w+Codes|C)\\.(?<name>\\w+)", RegexOptions.None);

    private static readonly Regex Reason = new("FailureReason\\.(?<reason>\\w+)", RegexOptions.None);

    [Fact]
    public void RetainedAutomaticFailureCodeKeepsItsDefaultReason()
    {
        Assert.Equal(FailureReason.Refused, RefusalCatalog.Specs[ParsimonyRefusalCodes.AutomaticFailed].DefaultReason);
    }

    [Fact]
    public void EverySpecsDefaultReasonIsTheOneItsCallSitesUse()
    {
        var observed = Observed();
        var problems = new List<string>();
        var undetermined = new List<string>();
        foreach (var (code, spec) in RefusalCatalog.Specs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!observed.TryGetValue(code, out var counts))
            {
                if (!NotDeterminable.ContainsKey(code)) undetermined.Add(code);
                continue;
            }

            if (NotDeterminable.ContainsKey(code)) problems.Add(code + " is listed as not determinable but the scan found " + Show(counts));
            var top = counts.Values.Max();
            var leaders = counts.Where(pair => pair.Value == top).Select(pair => pair.Key).ToList();
            if (!leaders.Contains(spec.DefaultReason.ToString()))
                problems.Add(code + " is " + spec.DefaultReason + " but its call sites say " + Show(counts));
            var isSplit = counts.Count > 1;
            if (isSplit != Split.ContainsKey(code))
                problems.Add(code + (isSplit ? " has split call sites " + Show(counts) + " with no allowlist entry"
                    : " is allowlisted as split but its call sites agree on " + Show(counts)));
            else if (isSplit && Split[code].Reasons != string.Join("+", counts.Keys.Order(StringComparer.Ordinal)))
                problems.Add(code + " split changed to " + Show(counts));
        }

        Assert.True(problems.Count == 0, "\n" + string.Join("\n", problems));
        Assert.True(undetermined.Count == 0, "Not determinable and not listed:\n" + string.Join("\n", undetermined));
        Assert.DoesNotContain(NotDeterminable.Keys, code => !RefusalCatalog.Specs.ContainsKey(code));
    }

    private static string Show(Dictionary<string, int> counts) =>
        string.Join("+", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "x" + pair.Value));

    // Registered code -> reason -> number of call sites naming it.
    private static Dictionary<string, Dictionary<string, int>> Observed()
    {
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in new[] { typeof(RefusalCodes), typeof(HostRefusalCodes), typeof(ParsimonyRefusalCodes) })
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral))
                byName.Add(field.Name, (string)field.GetRawConstantValue()!);
        var registered = byName.Values.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

        void Vote(string? code, string reason)
        {
            if (code is null) return;
            result.TryAdd(code, new Dictionary<string, int>(StringComparer.Ordinal));
            result[code][reason] = result[code].GetValueOrDefault(reason) + 1;
        }

        string? Resolve(Match token) => token.Groups["lit"].Success
            ? registered.Contains(token.Groups["lit"].Value) ? token.Groups["lit"].Value : null
            : byName.GetValueOrDefault(token.Groups["name"].Value);

        var src = Path.Combine(RepoPaths.FindRepoRoot(), "src");
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var sep = Path.DirectorySeparatorChar;
            if (file.Contains(sep + "obj" + sep)
                || file.Contains(sep + "Commands" + sep + "Refusals" + sep)
                || Path.GetFileName(file).StartsWith("RefusalCatalog", StringComparison.Ordinal)) continue;
            var text = File.ReadAllText(file);

            // A code spelled before a reason in the same statement, or a reason followed by `code: ...`.
            foreach (Match reason in Reason.Matches(text))
            {
                var before = text[Math.Max(0, reason.Index - 250)..reason.Index];
                before = before[(before.LastIndexOfAny([';', '{', '}']) + 1)..];
                foreach (Match token in CodeToken.Matches(before)) Vote(Resolve(token), reason.Groups["reason"].Value);
                var after = text.Substring(reason.Index + reason.Length, Math.Min(160, text.Length - reason.Index - reason.Length));
                var named = Regex.Match(after, "^[^;{}]*?\\bcode:\\s*(?<tok>\"[^\"]+\"|\\w+Codes\\.\\w+)");
                if (named.Success && CodeToken.Match(named.Groups["tok"].Value) is { Success: true } hit)
                    Vote(Resolve(hit), reason.Groups["reason"].Value);
            }

            foreach (var (helper, helperReason) in Helpers(text))
                foreach (Match call in Regex.Matches(text, "\\b" + helper + "(?:<[^>()]*>)?\\("))
                {
                    var args = text.Substring(call.Index + call.Length, Math.Min(200, text.Length - call.Index - call.Length));
                    var cut = args.IndexOf(';');
                    if (cut >= 0) args = args[..cut];
                    var commas = args.Select((ch, i) => (ch, i)).Where(p => p.ch == ',').Take(2).ToList();
                    if (commas.Count == 2) args = args[..commas[1].i];
                    foreach (Match token in CodeToken.Matches(args)) Vote(Resolve(token), helperReason);
                }

            // The tool argument exception defaults to InvalidArgument unless the call names a reason.
            foreach (Match call in Regex.Matches(text, "new ToolArgumentException\\("))
            {
                var statement = text.Substring(call.Index, Math.Min(400, text.Length - call.Index));
                statement = statement[..(statement.IndexOf(';') is var end and >= 0 ? end : statement.Length)];
                var first = CodeToken.Match(statement);
                if (first.Success)
                    Vote(Resolve(first), Reason.Match(statement) is { Success: true } named
                        ? named.Groups["reason"].Value
                        : nameof(FailureReason.InvalidArgument));
            }
        }

        return result;
    }

    // Methods in one file that take a code and construct a Refusal with a fixed reason.
    private static IEnumerable<(string Name, string Reason)> Helpers(string text)
    {
        foreach (Match parameter in Regex.Matches(text, "string (?<code>\\w*[cC]ode)\\b"))
        {
            var head = text[Math.Max(0, parameter.Index - 300)..parameter.Index];
            var open = Regex.Matches(head, "(?<name>\\w+)(?:<[^>()]*>)?\\(");
            if (open.Count == 0) continue;
            var name = open[^1].Groups["name"].Value;
            var body = text.Substring(parameter.Index, Math.Min(700, text.Length - parameter.Index));
            var made = Regex.Match(body, "new Refusal\\(\\s*" + parameter.Groups["code"].Value + "\\s*,\\s*FailureReason\\.(?<reason>\\w+)");
            if (!made.Success) continue;
            if (Regex.IsMatch(body[..made.Index], "\\n    (public|private|internal)\\s[^\\n]*\\(")) continue;
            yield return (name, made.Groups["reason"].Value);
        }
    }
}
