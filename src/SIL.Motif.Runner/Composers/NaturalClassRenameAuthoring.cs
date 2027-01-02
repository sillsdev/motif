using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Guarded name and/or abbreviation changes for one existing natural class in one writing system.</summary>
/// <param name="WritingSystem">Tag of the writing system whose name and/or abbreviation changes.</param>
/// <param name="ExpectedName">Current name the class must still have there; empty when it has none. Required with <paramref name="Name"/>.</param>
/// <param name="Name">New, nonblank name; null to leave the name unchanged.</param>
/// <param name="ExpectedAbbreviation">Current abbreviation the class must still have there; empty when it has none. Required with <paramref name="Abbreviation"/>.</param>
/// <param name="Abbreviation">New, nonblank abbreviation (letters, digits or hyphens); null to leave the abbreviation unchanged.</param>
public sealed record NaturalClassRename(
    string WritingSystem,
    string? ExpectedName = null,
    string? Name = null,
    string? ExpectedAbbreviation = null,
    string? Abbreviation = null);

/// <summary>
/// Shared parsing, validation, lowering and environment-string rewriting for natural-class name and abbreviation edits.
/// </summary>
public static class NaturalClassRenameAuthoring
{
    /// <summary>Kind of the related object reporting an environment string rewritten when a class abbreviation changes.</summary>
    public const string RewrittenEnvironmentKind = "environment-rewritten";

    /// <summary>Parses optional rename fields from an authored natural-class edit JSON object.</summary>
    public static NaturalClassRename? Parse(JsonElement authored, string constructName)
    {
        var hasWs = authored.TryGetProperty("writingSystem", out _);
        var hasExpectedName = authored.TryGetProperty("expectedName", out _);
        var hasName = authored.TryGetProperty("name", out _);
        var hasExpectedAbbreviation = authored.TryGetProperty("expectedAbbreviation", out _);
        var hasAbbreviation = authored.TryGetProperty("abbreviation", out _);
        if (!hasWs && !hasExpectedName && !hasName && !hasExpectedAbbreviation && !hasAbbreviation)
            return null;
        if (!hasExpectedName && !hasName && !hasExpectedAbbreviation && !hasAbbreviation)
            throw new ContractParseException(
                $"'{constructName}': 'writingSystem' requires 'expectedName' with 'name', 'expectedAbbreviation' with 'abbreviation', or both.");
        if (hasExpectedName != hasName)
            throw new ContractParseException(
                $"'{constructName}': 'expectedName' and 'name' must be supplied together.");
        if (hasExpectedAbbreviation != hasAbbreviation)
            throw new ContractParseException(
                $"'{constructName}': 'expectedAbbreviation' and 'abbreviation' must be supplied together.");
        if (!hasWs)
            throw new ContractParseException(
                $"'{constructName}': 'writingSystem' is required when renaming a natural class or changing its abbreviation.");
        return new NaturalClassRename(
            SoundSystemIntentParsing.Text(authored, "writingSystem"),
            hasExpectedName ? RequiredString(authored, "expectedName", constructName) : null,
            hasName ? SoundSystemIntentParsing.Text(authored, "name") : null,
            hasExpectedAbbreviation ? RequiredString(authored, "expectedAbbreviation", constructName) : null,
            hasAbbreviation ? SoundSystemIntentParsing.Text(authored, "abbreviation") : null);
    }

    /// <summary>
    /// Validates uniqueness and expected values, then emits name and/or abbreviation writes plus dependent
    /// environment-string rewrites when the class's effective abbreviation changes.
    /// </summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache,
        IPhNaturalClass naturalClass,
        CanonicalId target,
        NaturalClassRename rename,
        bool checkExpected,
        string constructName,
        string rationale,
        IReadOnlyList<OperationEnvelope>? extraEnvironmentDependencies = null,
        Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(naturalClass);
        ArgumentNullException.ThrowIfNull(rename);
        if (rename.Name is null && rename.Abbreviation is null)
            throw new InvalidOperationException(
                $"'{constructName}': give 'expectedName' with 'name', 'expectedAbbreviation' with 'abbreviation', or both.");
        if ((rename.ExpectedName is null) != (rename.Name is null))
            throw new InvalidOperationException(
                $"'{constructName}': 'expectedName' and 'name' must be supplied together.");
        if ((rename.ExpectedAbbreviation is null) != (rename.Abbreviation is null))
            throw new InvalidOperationException(
                $"'{constructName}': 'expectedAbbreviation' and 'abbreviation' must be supplied together.");

        var ws = cache.WritingSystemFactory.GetWsFromStr(rename.WritingSystem);
        if (string.IsNullOrWhiteSpace(rename.WritingSystem) || ws == 0)
            throw new InvalidOperationException(
                $"'{constructName}': writing system tag '{rename.WritingSystem}' is not known to this project.");

        var data = cache.LangProject.PhonologicalDataOA;
        var mint = mintId ?? (() => CanonicalId.Mint());
        var operations = new List<OperationEnvelope>();

        if (rename.Name is { } rawName)
        {
            SoundSystemAuthoring.RequireName(rawName);
            var currentName = naturalClass.Name.get_String(ws)?.Text ?? string.Empty;
            if (checkExpected && !SameNfc(currentName, rename.ExpectedName!))
                throw new InvalidOperationException(
                    $"'{constructName}': target '{target.Value}' is named '{currentName}' in '{rename.WritingSystem}'; " +
                    $"the intent expected '{rename.ExpectedName}'.");
            var clash = data.NaturalClassesOS.FirstOrDefault(other =>
                other.Guid != naturalClass.Guid &&
                SameNfc(other.Name.get_String(ws)?.Text ?? string.Empty, rawName));
            if (clash is not null)
                throw new InvalidOperationException(
                    $"'{constructName}': another natural class is already named '{rawName}' in '{rename.WritingSystem}' " +
                    $"('{CanonicalId.FromGuid(clash.Guid).Value}').");
            var newNameD = rawName.Normalize(NormalizationForm.FormD);
            if (!string.Equals(currentName, newNameD, StringComparison.Ordinal))
                operations.Add(new OperationEnvelope(mint(), PhNaturalClassNameOperationKinds.SetName,
                    target: target,
                    after: JsonSerializer.SerializeToElement(new { ws = rename.WritingSystem, text = newNameD }),
                    rationale: rationale));
        }

        if (rename.Abbreviation is { } rawAbbreviation)
        {
            SoundSystemAuthoring.RequireAbbreviation(rawAbbreviation);
            var currentAbbrev = naturalClass.Abbreviation.get_String(ws)?.Text ?? string.Empty;
            if (checkExpected && !SameNfc(currentAbbrev, rename.ExpectedAbbreviation!))
                throw new InvalidOperationException(
                    $"'{constructName}': target '{target.Value}' has abbreviation '{currentAbbrev}' in '{rename.WritingSystem}'; " +
                    $"the intent expected '{rename.ExpectedAbbreviation}'.");
            var newAbbrevD = rawAbbreviation.Normalize(NormalizationForm.FormD);
            var updatesBest = UpdatesBestAnalysisAbbreviation(cache, naturalClass, ws);
            var clash = data.NaturalClassesOS.FirstOrDefault(other =>
                other.Guid != naturalClass.Guid &&
                (SameNfd(other.Abbreviation.get_String(ws)?.Text, newAbbrevD) ||
                 (updatesBest && SameNfd(other.Abbreviation.BestAnalysisAlternative.Text, newAbbrevD))));
            if (clash is not null)
                throw new InvalidOperationException(
                    $"'{constructName}': another natural class already has abbreviation '{rawAbbreviation}' " +
                    $"('{CanonicalId.FromGuid(clash.Guid).Value}'); environment references would be ambiguous.");

            var oldBest = naturalClass.Abbreviation.BestAnalysisAlternative.Text;
            if (updatesBest && !SameNfd(oldBest, newAbbrevD))
            {
                var dangling = data.EnvironmentsOS.FirstOrDefault(env =>
                    UnusedObjects.BracketedNames(env.StringRepresentation?.Text)
                        .Any(token => SameNfd(token, newAbbrevD)));
                if (dangling is not null)
                    throw new InvalidOperationException(
                        $"'{constructName}': environment '{CanonicalId.FromGuid(dangling.Guid).Value}' " +
                        $"('{dangling.StringRepresentation?.Text?.Trim()}') already contains '[{rawAbbreviation}]'; " +
                        "renaming would silently bind it to this class.");
            }

            if (!string.Equals(currentAbbrev, newAbbrevD, StringComparison.Ordinal))
            {
                var abbrevOp = new OperationEnvelope(mint(), PhNaturalClassAbbreviationOperationKinds.SetAbbreviation,
                    target: target,
                    after: JsonSerializer.SerializeToElement(new { ws = rename.WritingSystem, text = newAbbrevD }),
                    rationale: rationale);
                operations.Add(abbrevOp);

                if (updatesBest && !string.IsNullOrWhiteSpace(oldBest) && oldBest != "***" &&
                    !SameNfd(oldBest, newAbbrevD))
                {
                    var envDeps = new List<OperationDependency> { new(abbrevOp.OperationId) };
                    if (extraEnvironmentDependencies is not null)
                        foreach (var dep in extraEnvironmentDependencies)
                            envDeps.Add(new OperationDependency(dep.OperationId));
                    var plan = PlanEnvironmentRewrites(cache, naturalClass, target, oldBest.Normalize(NormalizationForm.FormD),
                        newAbbrevD, constructName, envDeps, rationale, mint, extraEnvironmentDependencies);
                    if (plan.Refused.Count > 0)
                        throw new InvalidOperationException(
                            $"'{constructName}': abbreviation change from '{oldBest}' to '{rawAbbreviation}' cannot rewrite " +
                            $"{plan.Refused.Count} environment(s): {string.Join("; ", plan.Refused)}. Nothing is staged.");
                    operations.AddRange(plan.Operations);
                }
            }
        }

        return operations;
    }

    /// <summary>Lists the environment strings that would be rewritten for an abbreviation change.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadRewrittenEnvironments(
        LcmCache cache, CanonicalId target, NaturalClassRename? rename, string constructName)
    {
        if (rename?.Abbreviation is null) return [];
        if (!cache.ServiceLocator.ObjectRepository.TryGetObject(target.ToGuid(), out var obj) ||
            obj is not IPhNaturalClass naturalClass)
            return [];
        var ws = cache.WritingSystemFactory.GetWsFromStr(rename.WritingSystem);
        if (string.IsNullOrWhiteSpace(rename.WritingSystem) || ws == 0) return [];
        if (!UpdatesBestAnalysisAbbreviation(cache, naturalClass, ws)) return [];
        var oldBest = naturalClass.Abbreviation.BestAnalysisAlternative.Text;
        var newAbbrevD = rename.Abbreviation.Normalize(NormalizationForm.FormD);
        if (string.IsNullOrWhiteSpace(oldBest) || oldBest == "***" || SameNfd(oldBest, newAbbrevD)) return [];
        try
        {
            var plan = PlanEnvironmentRewrites(cache, naturalClass, target, oldBest.Normalize(NormalizationForm.FormD),
                newAbbrevD, constructName, [], string.Empty, () => CanonicalId.Mint(), null);
            return plan.Rewritten
                .Select(item => new ComposedRelatedObject(
                    RewrittenEnvironmentKind,
                    item.Id.Value,
                    $"'{item.OldText}' -> '{item.NewText}'",
                    [item.OldText, item.NewText]))
                .ToArray();
        }
        catch (InvalidOperationException)
        {
            return [];
        }
    }

    private sealed record RewrittenEnvironment(CanonicalId Id, string OldText, string NewText);

    private sealed record EnvironmentRewritePlan(
        IReadOnlyList<OperationEnvelope> Operations,
        IReadOnlyList<RewrittenEnvironment> Rewritten,
        IReadOnlyList<string> Refused);

    private static EnvironmentRewritePlan PlanEnvironmentRewrites(
        LcmCache cache,
        IPhNaturalClass targetClass,
        CanonicalId targetId,
        string oldAbbrevD,
        string newAbbrevD,
        string constructName,
        IReadOnlyList<OperationDependency> dependencies,
        string rationale,
        Func<CanonicalId> mint,
        IReadOnlyList<OperationEnvelope>? extraEnvironmentDependencies)
    {
        var data = cache.LangProject.PhonologicalDataOA;
        var matchingEnvs = data.EnvironmentsOS
            .Where(env => UnusedObjects.BracketedNames(env.StringRepresentation?.Text)
                .Any(token => SameNfd(token, oldAbbrevD)))
            .ToArray();
        if (matchingEnvs.Length == 0) return new([], [], []);

        if (data.NaturalClassesOS.Count(n => SameNfd(n.Abbreviation.BestAnalysisAlternative.Text, oldAbbrevD)) != 1)
            return new([], [], [$"abbreviation '{oldAbbrevD}' is shared by more than one natural class, so environment references are ambiguous"]);

        var vernWs = cache.DefaultVernWs;
        var vernTag = cache.WritingSystemFactory.GetStrFromWs(vernWs);
        var phonemeCodes = BuildPhonemeCodeIndex(cache, vernWs);
        var classes = data.NaturalClassesOS.ToArray();
        var removedMemberGuids = new HashSet<Guid>();
        var addedMemberIds = new List<CanonicalId>();
        if (extraEnvironmentDependencies is not null)
        {
            foreach (var op in extraEnvironmentDependencies)
            {
                if (op.Target is not { } t || t.ToGuid() != targetClass.Guid ||
                    op.After is not { ValueKind: JsonValueKind.Object } after ||
                    !after.TryGetProperty("member", out var memberProp) ||
                    memberProp.ValueKind != JsonValueKind.String ||
                    !CanonicalId.TryParse(memberProp.GetString(), out var memberId))
                    continue;
                if (op.Kind == PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments)
                    removedMemberGuids.Add(memberId.ToGuid());
                else if (op.Kind == PhNCSegmentsSegmentsOperationKinds.AddRefSegments)
                    addedMemberIds.Add(memberId);
            }
        }

        var operations = new List<OperationEnvelope>();
        var rewritten = new List<RewrittenEnvironment>();
        var refused = new List<string>();
        foreach (var environment in matchingEnvs)
        {
            var envId = SoundSystemAuthoring.Id(environment);
            var currentText = environment.StringRepresentation?.Text ?? string.Empty;
            try
            {
                var (left, right) = ParseEnvironment(currentText, phonemeCodes, classes);
                AuthorEnvironmentComposer.RequireWordBoundaryOnly(left);
                AuthorEnvironmentComposer.RequireWordBoundaryOnly(right);
                var updatedText = RenderPatternWithAbbreviation(
                    cache, left, right, targetId, newAbbrevD, removedMemberGuids, addedMemberIds);
                if (!string.Equals(
                        CompactEnvironment(updatedText),
                        CompactExpectedRewrite(currentText, oldAbbrevD, newAbbrevD),
                        StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "does not read back the same way after renaming the abbreviation (a phoneme with several spellings, or notation the typed contexts cannot hold)");
                operations.Add(new OperationEnvelope(
                    mint(),
                    PhEnvironmentStringRepresentationOperationKinds.Set,
                    target: envId,
                    after: JsonSerializer.SerializeToElement(new
                    {
                        ws = vernTag,
                        text = updatedText,
                        left = AuthorEnvironmentComposer.ContextPayload(left),
                        right = AuthorEnvironmentComposer.ContextPayload(right),
                    }),
                    dependsOn: dependencies,
                    rationale: rationale));
                rewritten.Add(new RewrittenEnvironment(envId, currentText.Trim(), updatedText));
            }
            catch (InvalidOperationException ex)
            {
                refused.Add($"{envId.Value} ('{currentText.Trim()}'): {ex.Message}");
            }
        }
        return new(operations, rewritten, refused);
    }

    private static Dictionary<string, IPhPhoneme?> BuildPhonemeCodeIndex(LcmCache cache, int vernWs)
    {
        var codes = new Dictionary<string, IPhPhoneme?>(StringComparer.Ordinal);
        foreach (var phoneme in SoundSystemAuthoring.FirstSet(cache).PhonemesOC)
            foreach (var code in phoneme.CodesOS)
            {
                var spelling = code.Representation.get_String(vernWs)?.Text?
                    .Replace("\u25CC", string.Empty).Normalize(NormalizationForm.FormD);
                if (string.IsNullOrWhiteSpace(spelling)) continue;
                if (codes.TryGetValue(spelling, out var existing) && existing != phoneme)
                    codes[spelling] = null;
                else
                    codes[spelling] = phoneme;
            }
        return codes;
    }

    private static (List<EnvironmentContext> Left, List<EnvironmentContext> Right) ParseEnvironment(
        string currentText,
        Dictionary<string, IPhPhoneme?> phonemeCodes,
        IReadOnlyCollection<IPhNaturalClass> classes)
    {
        var text = currentText.Normalize(NormalizationForm.FormD).Trim();
        var parts = text.StartsWith('/') ? text[1..].Split('_') : [];
        if (parts.Length != 2)
            throw new InvalidOperationException("is not of the form '/ left _ right'");
        var orderedCodes = phonemeCodes.Keys.OrderByDescending(code => code.Length).ToArray();
        return (ParseSide(parts[0], phonemeCodes, orderedCodes, classes),
                ParseSide(parts[1], phonemeCodes, orderedCodes, classes));
    }

    private static List<EnvironmentContext> ParseSide(
        string side,
        Dictionary<string, IPhPhoneme?> phonemeCodes,
        string[] orderedCodes,
        IReadOnlyCollection<IPhNaturalClass> classes)
    {
        var contexts = new List<EnvironmentContext>();
        var text = side.Trim();
        for (var at = 0; at < text.Length;)
        {
            if (char.IsWhiteSpace(text[at])) { at++; continue; }
            if (text[at] == '(')
            {
                var close = text.IndexOf(')', at + 1);
                if (close < 0) throw new InvalidOperationException("has an unclosed '('");
                var inner = ParseSide(text[(at + 1)..close], phonemeCodes, orderedCodes, classes);
                if (inner.Count != 1)
                    throw new InvalidOperationException($"optional group '({text[(at + 1)..close]})' must hold exactly one item");
                var item = inner[0];
                if (item.Boundary is not null || item.BoundaryMarker is not null)
                    throw new InvalidOperationException("a boundary cannot be optional in an environment");
                contexts.Add(item with { Minimum = 0, Maximum = 1 });
                at = close + 1;
                continue;
            }
            if (text[at] == '#') { contexts.Add(new(Boundary: "word")); at++; continue; }
            if (text[at] == '[')
            {
                var close = text.IndexOf(']', at + 1);
                if (close < 0) throw new InvalidOperationException("has an unclosed '['");
                var abbreviation = text[(at + 1)..close].Trim();
                var matches = classes.Where(n => SameNfd(n.Abbreviation.BestAnalysisAlternative.Text, abbreviation)).ToArray();
                if (matches.Length != 1)
                    throw new InvalidOperationException($"names '[{abbreviation}]', which is not exactly one natural class");
                contexts.Add(new(NaturalClass: SoundSystemAuthoring.Id(matches[0])));
                at = close + 1;
                continue;
            }
            var code = orderedCodes.FirstOrDefault(candidate => string.CompareOrdinal(text, at, candidate, 0, candidate.Length) == 0);
            if (code is null)
                throw new InvalidOperationException($"holds '{text[at]}', which is not a known phoneme code, [class], boundary '#' or optional item");
            var phoneme = phonemeCodes[code]
                ?? throw new InvalidOperationException($"phoneme code '{code}' is ambiguous across phonemes");
            contexts.Add(new(Phoneme: SoundSystemAuthoring.Id(phoneme)));
            at += code.Length;
        }
        return contexts;
    }

    private static string RenderPatternWithAbbreviation(
        LcmCache cache,
        IReadOnlyList<EnvironmentContext> left,
        IReadOnlyList<EnvironmentContext> right,
        CanonicalId renamedClassId,
        string newAbbrevD,
        HashSet<Guid> removedMemberGuids,
        IReadOnlyList<CanonicalId> addedMemberIds)
    {
        var leftText = RenderSide(cache, left, true, renamedClassId, newAbbrevD, removedMemberGuids, addedMemberIds);
        var rightText = RenderSide(cache, right, false, renamedClassId, newAbbrevD, removedMemberGuids, addedMemberIds);
        return $"/ {leftText} _ {rightText}".TrimEnd();
    }

    private static string RenderSide(
        LcmCache cache,
        IReadOnlyList<EnvironmentContext> contexts,
        bool left,
        CanonicalId renamedClassId,
        string newAbbrevD,
        HashSet<Guid> removedMemberGuids,
        IReadOnlyList<CanonicalId> addedMemberIds)
    {
        var tokens = new List<string>();
        for (var i = 0; i < contexts.Count; i++)
        {
            var context = contexts[i];
            string token;
            if (context.Phoneme is { } phonemeId)
            {
                var phoneme = SoundSystemAuthoring.RequirePhoneme(cache, phonemeId);
                var code = phoneme.CodesOS.Select(c => c.Representation.get_String(cache.DefaultVernWs)?.Text)
                    .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
                token = SoundSystemAuthoring.RequireEnvironmentLiteral(code!);
            }
            else if (context.NaturalClass is { } classId)
            {
                var naturalClass = ReferenceFieldLowering.Resolve<IPhNaturalClass>(cache, classId, "NaturalClassRename");
                var isRenamed = CanonicalId.ByGuid.Equals(classId, renamedClassId);
                var abbreviation = isRenamed ? newAbbrevD : naturalClass.Abbreviation.BestAnalysisAlternative.Text;
                SoundSystemAuthoring.RequireAbbreviation(abbreviation!);
                if (naturalClass is IPhNCSegments segments)
                {
                    var memberIds = isRenamed
                        ? segments.SegmentsRC.Where(m => !removedMemberGuids.Contains(m.Guid))
                            .Select(SoundSystemAuthoring.Id)
                            .Concat(addedMemberIds)
                            .Distinct(CanonicalId.ByGuid)
                            .ToArray()
                        : segments.SegmentsRC.Select(SoundSystemAuthoring.Id).ToArray();
                    if (memberIds.Length == 0)
                        throw new InvalidOperationException("an empty natural class cannot condition an environment");
                    foreach (var memberId in memberIds)
                        SoundSystemAuthoring.RequirePhoneme(cache, memberId);
                }
                else if (naturalClass is IPhNCFeatures features &&
                         (features.FeaturesOA is null || features.FeaturesOA.FeatureSpecsOC.Count == 0))
                    throw new InvalidOperationException("an empty feature class cannot condition an environment");
                token = $"[{abbreviation}]";
            }
            else
            {
                if (context.Boundary == "word" && i != (left ? 0 : contexts.Count - 1))
                    throw new InvalidOperationException("a word boundary must be at the outer edge of its context");
                token = context.Boundary == "word" ? "#" : "+";
            }

            if (context.Minimum is null && context.Maximum is null)
                tokens.Add(token);
            else
            {
                var minimum = context.Minimum ?? 0;
                var maximum = context.Maximum ?? minimum;
                for (var repeat = 0; repeat < minimum; repeat++) tokens.Add(token);
                for (var repeat = minimum; repeat < maximum; repeat++) tokens.Add($"({token})");
            }
        }
        return string.Join(" ", tokens);
    }

    private static string CompactEnvironment(string text) =>
        CompactExpectedRewrite(text, null, null);

    private static string CompactExpectedRewrite(string text, string? oldAbbrevD, string? newAbbrevD)
    {
        var normalized = text.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(normalized.Length);
        for (var i = 0; i < normalized.Length;)
        {
            if (char.IsWhiteSpace(normalized[i])) { i++; continue; }
            if (normalized[i] == '[')
            {
                var close = normalized.IndexOf(']', i + 1);
                if (close >= 0)
                {
                    var token = normalized[(i + 1)..close].Trim();
                    result.Append('[');
                    result.Append(oldAbbrevD is not null && newAbbrevD is not null && SameNfd(token, oldAbbrevD)
                        ? newAbbrevD
                        : token);
                    result.Append(']');
                    i = close + 1;
                    continue;
                }
            }
            result.Append(normalized[i]);
            i++;
        }
        return result.ToString();
    }

    private static bool UpdatesBestAnalysisAbbreviation(
        LcmCache cache, IPhNaturalClass naturalClass, int ws)
    {
        if (ws == cache.DefaultAnalWs) return true;
        var defaultText = naturalClass.Abbreviation.get_String(cache.DefaultAnalWs)?.Text;
        if (!string.IsNullOrEmpty(defaultText)) return false;
        var currentAnalysis = cache.ServiceLocator.WritingSystems.CurrentAnalysisWritingSystems;
        var wsIndex = -1;
        for (var i = 0; i < currentAnalysis.Count; i++)
        {
            if (currentAnalysis[i].Handle == ws) { wsIndex = i; break; }
        }
        if (wsIndex >= 0)
        {
            for (var i = 0; i < wsIndex; i++)
            {
                if (!string.IsNullOrEmpty(naturalClass.Abbreviation.get_String(currentAnalysis[i].Handle)?.Text))
                    return false;
            }
            return true;
        }
        var best = naturalClass.Abbreviation.BestAnalysisAlternative;
        var bestText = best.Text;
        if (string.IsNullOrEmpty(bestText) || bestText == "***") return false;
        return best.get_PropertiesAt(0).GetIntPropValues((int)FwTextPropType.ktptWs, out _) == ws;
    }

    private static string RequiredString(JsonElement authored, string propertyName, string constructName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
            throw new ContractParseException($"'{constructName}': '{propertyName}' is required and must be a string.");
        return value.GetString()!;
    }

    private static bool SameNfc(string left, string right) =>
        string.Equals(left.Normalize(NormalizationForm.FormC), right.Normalize(NormalizationForm.FormC),
            StringComparison.Ordinal);

    private static bool SameNfd(string? left, string? right) =>
        !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
        string.Equals(left.Normalize(NormalizationForm.FormD), right.Normalize(NormalizationForm.FormD),
            StringComparison.Ordinal);
}
