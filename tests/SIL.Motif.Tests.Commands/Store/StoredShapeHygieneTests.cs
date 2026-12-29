using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SIL.Motif.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The stored-shape corpus is committed to a public repository, so a sample may hold structure only: its strings are either
/// words the product defines or placeholders no real id, digest, date or word fits, and its numbers are fixed ones.
/// </summary>
public sealed class StoredShapeHygieneTests
{
    private static readonly Assembly[] Product =
    [
        typeof(MotifJson).Assembly, typeof(MotifSchema).Assembly, typeof(AssessmentRepository).Assembly,
        typeof(BoundDryRunAnchor).Assembly, typeof(ProposalCommands).Assembly,
    ];

    private static readonly Regex Token = new("^[A-Za-z][A-Za-z0-9_.:-]*$");

    // A fixed sentence of the stored contracts, such as a notice a validator compares against.
    private static readonly Regex Phrase = new("^[A-Za-z][ -~]*[ ][ -~]*$");

    private static IEnumerable<Type> ProductTypes() => Product.SelectMany(a =>
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.OfType<Type>(); }
    });

    private const BindingFlags AllMembers = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // Enum member names and string constants of every product type, each with where it is defined.
    private static string DerivedValues()
    {
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in ProductTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            if (type.IsEnum)
                foreach (var name in Enum.GetNames(type)) found.TryAdd(name, "enum " + type.FullName);
            foreach (var field in type.GetFields(AllMembers).Where(f => f is { IsLiteral: true } && f.FieldType == typeof(string)))
                if (field.GetRawConstantValue() is string value && value.Length is >= 2 and <= 60 && Token.IsMatch(value))
                    found.TryAdd(value, $"const {type.FullName}.{field.Name}");
        }
        foreach (var assembly in Product.OrderBy(a => a.GetName().Name, StringComparer.Ordinal))
        {
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(assembly.Location));
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.UserStringHandle(0);
            while (!(handle = System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetNextHandle(metadata, handle)).IsNil)
                if (metadata.GetUserString(handle) is { Length: >= 2 and <= 200 } literal && (literal.Length <= 40 && Token.IsMatch(literal) && (literal.Length >= 4 || literal.Any(c => !char.IsLetter(c))) || assembly == typeof(MotifJson).Assembly && Phrase.IsMatch(literal)))
                    found.TryAdd(literal, "literal " + assembly.GetName().Name);
        }
        return "# Words the product defines that a stored record may hold: enum member names, string constants and string literals, with where each is defined.\n" +
            "# Dumped by StoredShapeHygieneTests.TheAllowlistComesFromTheProductsOwnDefinitions; never committed.\n" +
            string.Concat(found.Select(pair => $"{pair.Key}\t{pair.Value}\n"));
    }

    // Property, field and JSON property names of every product type, first letter upper-cased.
    private static string DerivedKeys()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in ProductTypes())
        {
            foreach (var member in type.GetMembers(AllMembers).Where(m => m.MemberType is MemberTypes.Property or MemberTypes.Field))
            {
                names.Add(member.Name);
                if (member.GetCustomAttribute<JsonPropertyNameAttribute>() is { } attribute) names.Add(attribute.Name);
            }
            foreach (var parameter in type.GetConstructors(AllMembers).SelectMany(c => c.GetParameters()))
                if (parameter.Name is { } name) names.Add(name);
        }
        return "# Property and field names of the product's types: the keys a stored record may hold.\n" +
            "# Dumped by StoredShapeHygieneTests.TheAllowlistComesFromTheProductsOwnDefinitions; never committed.\n" +
            string.Concat(names.Where(n => Regex.IsMatch(n, "^[A-Za-z][A-Za-z0-9]*$")).Select(n => char.ToUpperInvariant(n[0]) + n[1..]).Distinct()
                .Order(StringComparer.Ordinal).Select(n => n + "\n"));
    }

    // MOTIF_DUMP_STORED_SHAPES_ALLOWLIST=<dir> writes the two allowlist files the tool reads.
    [Fact]
    public void TheAllowlistComesFromTheProductsOwnDefinitions()
    {
        var values = DerivedValues();
        var keys = DerivedKeys();
        if (Environment.GetEnvironmentVariable("MOTIF_DUMP_STORED_SHAPES_ALLOWLIST") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "allowed-values.txt"), values, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(directory, "allowed-keys.txt"), keys, new UTF8Encoding(false));
        }
        Assert.Contains("\nBusy\t", values);
        Assert.Contains("\nDeclaredSets\n", keys);
        Assert.DoesNotContain("\nplainword\t", values);
    }

    private static string Normalise(string value) => value.Replace("-", "").Replace("_", "").ToLowerInvariant();

    // Values a removed type defined, which samples of older stored rows still hold.
    private static readonly string[] RetiredValues = ["comparable", "not-comparable", "statement-usage"];

    // Members a type no longer has, which samples of older stored rows still hold.
    private static readonly string[] RetiredKeys = ["AttemptRecorded", "Hold", "OptedIn"];

    private static readonly Lazy<HashSet<string>> AllowedValues = new(() =>
        DerivedValues().Split('\n').Where(l => l.Length > 0 && l[0] != '#')
            .Select(l => l.Split((char)9)[0]).Concat(RetiredValues)
            .Select(w => Token.IsMatch(w) ? Normalise(w) : w).ToHashSet(StringComparer.Ordinal));

    private static readonly Lazy<HashSet<string>> AllowedKeys = new(() =>
        DerivedKeys().Split('\n').Where(l => l.Length > 0 && l[0] != '#').Concat(RetiredKeys).ToHashSet(StringComparer.Ordinal));

    private static bool IsAllowedValue(string s) => s.Length >= 2 && (Token.IsMatch(s) ? AllowedValues.Value.Contains(Normalise(s)) : AllowedValues.Value.Contains(s));

    private static bool IsAllowedKey(string s) => s.Length > 0 && AllowedKeys.Value.Contains(char.ToUpperInvariant(s[0]) + s[1..]);

    // Placeholders are counters in a fixed template: a real id, digest or date never fits one.
    private static bool IsPlaceholder(string s)
    {
        if (s.Length == 0 || s is "1" or "00:00:01") return true;
        if (Regex.IsMatch(s, "^[0-9a-f]{8}-0000-0000-0000-000000000001$") && Convert.ToInt32(s[..8], 16) < 1000000) return true;
        if (Regex.IsMatch(s, "^(sha256:)?0{10,}[0-9a-f]{1,6}$")) return true;
        if (Regex.IsMatch(s, @"^2026-01-01([T ][0:.]+(Z|[+-]00:00)?)?$")) return true;
        if (!Regex.IsMatch(s, "^[A-Za-z0-9_-]{22}$")) return false;
        var bytes = Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + "==");
        return bytes.Length == 16 && bytes[3] == 0 && bytes[4..15].All(b => b == 0) && bytes[15] == 1;
    }

    private static IEnumerable<string> Leaks(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject o:
                if (o.Count(p => !IsAllowedKey(p.Key)) > 2) yield return $"{path}: more than two dictionary entries";
                foreach (var (name, child) in o)
                {
                    if (!IsPlaceholder(name) && !IsAllowedKey(name) && !IsAllowedValue(name)) yield return $"{path}/<key {name}>";
                    foreach (var leak in Leaks(child, path + "/" + name)) yield return leak;
                }
                break;
            case JsonArray a:
                if (a.Count > (path.EndsWith("/flagEvidence", StringComparison.Ordinal) ? 5 : 2)) yield return $"{path}: {a.Count} elements, at most 2 are kept (5 for flagEvidence)";
                foreach (var child in a)
                    foreach (var leak in Leaks(child, path + "[]")) yield return leak;
                break;
            case JsonValue v when v.TryGetValue<string>(out var s):
                if (!IsPlaceholder(s) && !IsAllowedValue(s)) yield return $"{path}: {s}";
                break;
            case JsonValue v when v.TryGetValue<bool>(out _): break;
            case JsonValue v:
                if (v.ToJsonString() is not ("1" or "-1" or "1.5" or "-1.5")) yield return $"{path}: number {v.ToJsonString()}";
                break;
        }
    }

    private static readonly Assembly Test = typeof(StoredShapeHygieneTests).Assembly;

    public static IEnumerable<object[]> Samples() => Test.GetManifestResourceNames()
        .Where(n => n.StartsWith("StoredShapes/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Samples))]
    public void ASampleHoldsStructureOnly(string resource)
    {
        using var stream = Test.GetManifestResourceStream(resource)!;
        var leaks = Leaks(JsonNode.Parse(new StreamReader(stream).ReadToEnd()), "").ToList();
        Assert.True(leaks.Count == 0, $"{resource} holds content that is neither a product word nor a placeholder:\n" + string.Join('\n', leaks.Take(20)));
    }

    [Fact]
    public void ThePlaceholderRuleRefusesRealLookingContent()
    {
        foreach (var real in new[] { "plainword", "pre-", "q:Z-AB", "setone-gold", "REC-19", "0123456789abcdef", "sha256:0123456789abcdef0123456789abcdef",
            "report-kind/0123456789abcdef0123456789abcdef", "2025-03-04T10:11:12Z", "5d9b6f0c-1111-2222-3333-444455556666", "AAAAAAAAAAAAAAAAAAAAAA" })
            Assert.False(IsPlaceholder(real) || IsAllowedValue(real), real);
        Assert.NotEmpty(Leaks(new JsonObject { ["surface"] = "plainword", ["n"] = 5683 }, ""));
        Assert.Empty(Leaks(JsonNode.Parse("""{"declaredSets":[],"count":1}"""), ""));
    }
}
