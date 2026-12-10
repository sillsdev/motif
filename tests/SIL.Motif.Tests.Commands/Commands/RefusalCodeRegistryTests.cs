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
/// <see cref="RefusalCodes"/>, <see cref="HostRefusalCodes"/> and <see cref="ParsimonyRefusalCodes"/> together are the closed registry of every
/// refusal code: each constant is well formed and unique, and no code appears in the source that the registry
/// does not name.
/// </summary>
public sealed class RefusalCodeRegistryTests
{
    private static readonly Regex WellFormed = new("^[a-z]+(?:-[a-z]+)*(?:\\.[a-z0-9]+(?:-[a-z0-9]+)*)+$", RegexOptions.None);

    // A filename is shaped like a refusal code, so the scan would report "instructions.md" as one.
    private static readonly HashSet<string> FileExtensions = new(StringComparer.Ordinal)
    {
        "bak", "db", "dll", "dylib", "exe", "fwdata", "json", "jsonl", "ldml", "lock", "md", "png", "py", "sqlite",
        "tsv", "txt", "xml", "zip",
    };

    // Dotted literals that are no refusal code: findings, cgroups, SQL tables, spans, PanGloss screen reasons.
    private static readonly Regex NotRefusalCodes = new(
        "^(?:pangloss\\.[a-z-]+$|construct\\.guess-roots$|shape\\.invalid$|cause\\.detail$|ambiguity\\.ids$|(?:vs\\.(?:parse\\.state|readings|signatures?|change)|twin\\.(?:form|in-corpus|parse\\.state|readings|tokens)|parse\\.tokens)$|change\\.(?:abstract|at|dropped|gained|kind|left|right)$|letters\\.(?:dropped|gained)$|assess\\.unavailable$|review\\.detail-unavailable$|motif\\.(?:review-word-set|proposal-review-report)$|motif\\.(?:list|block)\\.|proposal\\.(?:rationale|read)$|delta\\.|cgroup\\.|cpu\\.|memory\\.|facts\\.|sil\\.lcmodel$|parse\\.(?:allomorph\\.|state$)|base\\.(?:parse\\.state|readings)$|" +
        "lexicon\\.(?:stem-typed-as-content-word|duplicate-entry|affix-hyphen-on-wrong-side)$|" +
        "job\\.claim-lost$|source\\.machine-local-path$|grammar\\.(?:allomorph\\.shadowed$|compile\\.failed$|empty-lexicon|orphan-environment|required-slot-empty|negated-feature-value|derived-stem-keeps-from-class|template-has-no-slots|phoneme-spelling-ambiguous|phoneme-case-alias-missing|natural-class-member-without-code|phoneme-never-used$|natural-class-matches-unspecified-phonemes$|compound-nonhead-no-root$|allomorph-environment-ignored-by-parser|allomorph-repeats-environment-material|restricted-solid-blocks-hyphen|stored-analysis\\.)|" +
        "compose\\.(?:repeated-condition|whole-word-environment|one-stem-inflection-class|compound-nonhead-stem-name|compound-feature-no-stem|compound-before-compounding-not-honoured|shadowed-alternate|kept-apart)$|" +
        "dry-run\\.(?:kept-apart|alternate-form-blocked)$|" +
        "compare\\.(?:apply-filter|short-matrix-walk)$|context\\.publish-to-pages$|layout\\.(?:arrange|host-measure|measure)$|" +
        "(?:gdr|guide)\\.|panes\\.|results-in-text\\.|review\\.(?:load|rebuild-entries)$|shell\\.(?:raise-freshness|update-notice-band)$|" +
        "switch\\.|view\\.switch$|visible-lifetime\\.|root\\.class$)", RegexOptions.None);

    private static IReadOnlyList<(string Name, string Value)> Registry() =>
        new[] { typeof(RefusalCodes), typeof(HostRefusalCodes), typeof(ParsimonyRefusalCodes) }
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.IsLiteral && field.FieldType == typeof(string))
                .Select(field => (type.Name + "." + field.Name, (string)field.GetRawConstantValue()!)))
            .ToList();

    [Fact]
    public void RegistryConstantsAreWellFormedAndUnique()
    {
        var registry = Registry();
        Assert.NotEmpty(registry);
        Assert.Empty(registry.Where(entry => !WellFormed.IsMatch(entry.Value)).Select(entry => entry.Name + " = " + entry.Value));
        Assert.Empty(registry.GroupBy(entry => entry.Value, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key + " is declared by " + string.Join(", ", group.Select(entry => entry.Name))));
    }

    [Fact]
    public void RegistryCoversEveryCodeTheSourceUses()
    {
        var registered = Registry().Select(entry => entry.Value).ToHashSet(StringComparer.Ordinal);
        var used = CodeLiteralsInSource();

        Assert.Empty(used.Where(code => !registered.Contains(code)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ReviewCaptureRefusalsHaveRegisteredRefusedContracts()
    {
        Assert.Equal(FailureReason.Refused, RefusalCatalog.Specs[RefusalCodes.TrialReviewBaselineChanged].DefaultReason);
        Assert.Equal(FailureReason.Refused, RefusalCatalog.Specs[RefusalCodes.TrialReviewInputUnavailable].DefaultReason);
    }

    [Fact]
    public void EveryRegisteredCodeHasASpec()
    {
        var registered = Registry().Select(entry => entry.Value).ToHashSet(StringComparer.Ordinal);

        Assert.Empty(registered.Where(code => !RefusalCatalog.Specs.ContainsKey(code)).Order(StringComparer.Ordinal));
        Assert.Empty(RefusalCatalog.Specs.Keys.Where(code => !registered.Contains(code)).Order(StringComparer.Ordinal));
        Assert.All(RefusalCatalog.Specs, pair => Assert.Equal(pair.Key, pair.Value.Code));
    }

    [Fact]
    public void ABadCursorOrLimitRefusesWithPagingInvalidAndNoOtherCodeNamesACursorOrAPage()
    {
        var offenders = RefusalCatalog.Specs.Keys
            .Where(code => code != RefusalCodes.PagingInvalid &&
                Regex.IsMatch(code, "cursor|page|continuation|offset", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .Order(StringComparer.Ordinal).ToArray();

        Assert.Equal("paging.invalid", RefusalCodes.PagingInvalid);
        Assert.Empty(offenders);
    }

    [Fact]
    public void EveryAreaMethodIsFoundAndTheWindowCodesAreThePinnedSet()
    {
        var methods = typeof(RefusalCatalog).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.Name.StartsWith("Specs", StringComparison.Ordinal) || method.Name.StartsWith("WindowCodes", StringComparison.Ordinal))
            .Where(method => !method.IsSpecialName)
            .ToList();
        var specAreas = methods.Where(method => method.Name.StartsWith("Specs", StringComparison.Ordinal)).Select(method => method.Name["Specs".Length..]).ToList();
        var windowAreas = methods.Where(method => method.Name.StartsWith("WindowCodes", StringComparison.Ordinal)).ToList();

        Assert.Empty(methods.Where(method => !method.IsPrivate || !method.IsStatic || method.GetParameters().Length != 0 ||
            method.ReturnType != (method.Name.StartsWith("Specs", StringComparison.Ordinal) ? typeof(IEnumerable<RefusalSpec>) : typeof(IEnumerable<string>)))
            .Select(method => method.Name));
        Assert.All(windowAreas, method => Assert.Contains(method.Name["WindowCodes".Length..], specAreas));

        var window = windowAreas.SelectMany(method => (IEnumerable<string>)method.Invoke(null, null)!).ToList();
        Assert.All(window, code => Assert.Contains(code, RefusalCatalog.Specs.Keys));
        Assert.Equal(window.Count, window.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(203, window.Count);
        Assert.Equal(window.Order(StringComparer.Ordinal), RefusalCatalog.Specs.Values.Where(spec => spec.ShownInWindow).Select(spec => spec.Code).Order(StringComparer.Ordinal));
    }

    // Dotted lower-case literals in every product project's source, minus those that end in a file extension.
    private static HashSet<string> CodeLiteralsInSource()
    {
        var codePattern = new Regex("\"((?:[a-z][a-z-]*\\.)+[a-z][a-z-]*)\"", RegexOptions.None);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var src = Path.Combine(RepoPaths.FindRepoRoot(), "src");
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            foreach (Match match in codePattern.Matches(File.ReadAllText(file)))
            {
                var literal = match.Groups[1].Value;
                if (FileExtensions.Contains(literal[(literal.LastIndexOf('.') + 1)..])) continue;
                if (!NotRefusalCodes.IsMatch(literal)) codes.Add(literal);
            }
        }
        return codes;
    }
}
