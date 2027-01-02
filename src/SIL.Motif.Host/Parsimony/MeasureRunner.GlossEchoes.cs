using System.Text.Json;
using SIL.Motif.Contract.Diagnostics;
using SIL.Motif.Contract.Parsimony;

namespace SIL.Motif.Host.Parsimony;

public static partial class MeasureRunner
{
    internal static ParsimonyMeasureResult DecideGlossEchoesForm(MeasureDefinition measure, GlossEchoInput input,
        MeasureContext context)
    {
        // One echo per sense: the smallest gloss and form, so the finding does not depend on the row order.
        var echoes = new Dictionary<string, (GlossEchoCandidate Candidate, string Gloss, string Form)>(StringComparer.Ordinal);
        foreach (var candidate in input.Candidates)
        {
            var gloss = TrimMarks(candidate.Gloss);
            var form = TrimMarks(candidate.Form);
            var isAffix = SurfaceEchoDetector.HasAffixMarker(candidate.Form);
            if (form.Length == 0 || !GlossEchoes(gloss, form, isAffix)) continue;
            if (echoes.TryGetValue(candidate.SenseGuid, out var kept))
            {
                var order = string.CompareOrdinal(kept.Gloss, gloss);
                if (order == 0) order = string.CompareOrdinal(kept.Form, form);
                if (order <= 0) continue;
            }
            echoes[candidate.SenseGuid] = (candidate, gloss, form);
        }
        var findings = echoes.Values.OrderBy(item => item.Candidate.EntryGuid, StringComparer.Ordinal)
            .ThenBy(item => item.Candidate.SenseGuid, StringComparer.Ordinal)
            .Select(item => GlossEchoFinding(measure, context, item.Candidate, item.Gloss, item.Form, input.GlossedSenses))
            .ToArray();
        return Result(measure, ParsimonyMeasureStatus.Computed, input.GlossedSenses, findings.LongLength, findings, null);
    }

    private static ParsimonyFinding GlossEchoFinding(MeasureDefinition measure, MeasureContext context,
        GlossEchoCandidate candidate, string gloss, string form, long glossedSenses)
    {
        var identity = ParsimonyFindingIdentity.SenseIdentity(candidate.EntryGuid, candidate.SenseGuid);
        var name = context.Describe(candidate.EntryGuid) is { } words ? $"\"{words}\"" : candidate.EntryGuid;
        var normGloss = gloss.Normalize(System.Text.NormalizationForm.FormD);
        var normForm = form.Normalize(System.Text.NormalizationForm.FormD);
        var shape = normGloss.Length == normForm.Length
            ? "the form"
            : normGloss.StartsWith(normForm + ".", StringComparison.OrdinalIgnoreCase)
                ? "the form plus a dotted suffix"
                : "an affix label plus the form";
        var references = candidate.LexemeAllomorphGuid is null ? []
            : new[] { new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.Allomorph,
                candidate.LexemeAllomorphGuid) };
        return new ParsimonyFinding(
            ParsimonyFindingIdentity.GroupFindingId(measure.Id, identity), measure.Id, measure.Axis, measure.Tier,
            new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group, identity,
                GroupKind: ParsimonyGroupKind.GlossEchoesForm),
            ParsimonyFindingIdentity.EntryGroupKey(candidate.EntryGuid),
            new ParsimonyMeasureNumber(1, glossedSenses, measure.Unit), measure.Threshold!,
            MeasureEvidence.Compute(measure, context.Digest, JsonSerializer.Serialize(new
            {
                candidate.EntryGuid, candidate.SenseGuid, gloss, form,
            })),
            references, measure.RecipeLink,
            [$"The gloss \"{gloss}\" of entry {name} echoes {shape}, \"{form}\", ignoring hyphens.",
             "Only the grammar facts were read; Text content was not used."],
            ParsimonyVerification.NotRun);
    }

    /// <summary>
    /// Whether a gloss echoes a form case-insensitively (<c>form</c>, <c>form.SUFFIX</c>, or affix <c>LABEL.form</c>),
    /// excluding Title-Case proper-name stems.
    /// </summary>
    internal static bool GlossEchoes(string gloss, string form, bool? isAffix = null) =>
        SurfaceEchoDetector.MatchGlossToForm(
            gloss, form, isAffix ?? SurfaceEchoDetector.HasAffixMarker(form), out _) is not null;
}
