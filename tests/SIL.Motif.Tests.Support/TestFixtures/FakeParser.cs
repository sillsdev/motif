using System.Text;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Platform;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Points a test at the fake <c>pangloss</c> executable and writes the behaviour it should take.
/// </summary>
/// <remarks>
/// The fake honours the real command contract, so a test using it exercises the genuine process boundary
/// — argument building, stream draining, exit codes, cancellation and report parsing — without a Rust
/// build or a grammar a parser would accept. Behaviour travels in a file beside the grammar source rather
/// than in the environment, so parallel test classes cannot see each other's settings.
/// </remarks>
internal static class FakeParser
{
    private const string BehaviourFileName = "_fake-pangloss.json";
    private const string WrongDescriptionFileName = "_fake-pangloss-wrong-description";
    private const string RecordInvocationsSentinel = "_fake-pangloss-record-invocations";
    private const string InvocationsFileName = "_pangloss-invocations.log";
    private const string StoredAnalysesFileName = "_pangloss-stored-analyses.log";

    internal static string ExecutableFileName => HostPlatform.IsWindows ? "pangloss.exe" : "pangloss";

    /// <summary>
    /// The fake parser's path: a directory below the test binaries, never beside them, because parser
    /// discovery prefers an executable sitting next to the running application.
    /// </summary>
    internal static string ExecutablePath
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "fake-pangloss", ExecutableFileName);
            if (!File.Exists(path))
                throw new FileNotFoundException("The fake parser was not built beside the tests.", path);
            return path;
        }
    }

    /// <summary>
    /// The fake parser for this test where this platform has no pinned parser and none is found, and nothing
    /// otherwise: a Trial that a test seeds authorizes no Apply unless a PanGloss version can be read.
    /// </summary>
    internal static IDisposable? WhenNonePinned()
    {
        if (PinnedHere() || PanGlossExecutable.TryLocate() is not null) return null;
        return AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = ExecutablePath });
    }

    /// <summary>A parser path that names no file, so this flow finds no parser at all.</summary>
    internal static string MissingPath => Path.Combine(AppContext.BaseDirectory, "no-parser", ExecutableFileName);

    /// <summary>Runs this flow as a machine with no parser would, until disposed.</summary>
    internal static IDisposable Nowhere() =>
        AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = MissingPath });

    // A pinned parser that is missing is a broken setup, which the tests must report.
    private static bool PinnedHere()
    {
        using var pin = JsonDocument.Parse(File.ReadAllText(Path.Combine(SourceTree.Root, "pangloss-release.json")));
        return pin.RootElement.GetProperty("assets").TryGetProperty(RuntimeInformation.RuntimeIdentifier, out _);
    }

    /// <summary>Tells the fake how to behave for candidates exported into this directory.</summary>
    internal static void Behave(string candidateDirectory, object behaviour) =>
        File.WriteAllText(Path.Combine(candidateDirectory, BehaviourFileName),
            JsonSerializer.Serialize(behaviour));

    /// <summary>
    /// Tells one copy of the fake (from <see cref="Copy"/>) how to behave wherever its candidate is exported,
    /// for work such as a Trial whose candidate lands in a directory the test cannot know in advance.
    /// </summary>
    internal static void BehaveBesideExecutable(string copiedExecutable, object behaviour) =>
        Behave(Path.GetDirectoryName(copiedExecutable)!, behaviour);

    internal static void WriteFactsFixture(string copiedExecutable, object fixture) =>
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copiedExecutable)!, "_fake-pangloss-facts.json"),
            JsonSerializer.Serialize(fixture));

    internal static void WriteCandidateFactsFixture(string copiedExecutable, object fixture) =>
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copiedExecutable)!, "_fake-pangloss-candidate-facts.json"),
            JsonSerializer.Serialize(fixture));

    internal static void WriteGrammarDigest(string copiedExecutable, string hexDigest)
    {
        GiveOwnBytes(copiedExecutable);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copiedExecutable)!, "_fake-pangloss-grammar-digest"),
            hexDigest);
    }

    /// <summary>Gives the copy the bytes of <paramref name="other"/>, so Motif takes both for one parser build.</summary>
    internal static void TakeBuildOf(string copiedExecutable, string other) =>
        File.Copy(other, copiedExecutable, overwrite: true);

    /// <summary>Makes the grammar digest follow how often the project file holds <paramref name="text"/>.</summary>
    internal static void WriteGrammarDigestCounting(string copiedExecutable, string text)
    {
        GiveOwnBytes(copiedExecutable);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copiedExecutable)!, "_fake-pangloss-grammar-digest-count"), text);
    }

    /// <summary>A project whose file holds <paramref name="text"/> is a different grammar, with this digest.</summary>
    internal static void WriteGrammarDigestWhenHolding(string copiedExecutable, string text, string hexDigest)
    {
        GiveOwnBytes(copiedExecutable);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copiedExecutable)!, "_fake-pangloss-grammar-digest-when"),
            text + "\t" + hexDigest);
    }

    internal static void OmitDescribeEntries(string copiedExecutable, params string[] entries) =>
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copiedExecutable)!,
            "_fake-pangloss-describe-omissions.json"), JsonSerializer.Serialize(entries));

    internal static void AddStatsDescribeFlags(
        string copiedExecutable, params (string Name, bool TakesValue)[] flags) =>
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copiedExecutable)!,
            "_fake-pangloss-additional-stats-flags.json"),
            JsonSerializer.Serialize(flags.Select(flag => new { flag.Name, flag.TakesValue })));
    internal static void BehaveInPhasesBesideExecutable(
        string copiedExecutable, string subcommand, params object[] phases) =>
        BehaveBesideExecutable(copiedExecutable,
            new { phases = new Dictionary<string, object[]> { [subcommand] = phases } });

    internal static object TraceBehavior(string word, string signature, string sourceRule) => new
    {
        traceSignature = signature,
        traceJson = JsonSerializer.Serialize(new
        {
            type = "WordAnalysis",
            inputShape = word,
            children = new[]
            {
                new
                {
                    type = "MorphologicalRuleAnalysis",
                    source = sourceRule,
                    children = new[] { new { type = "Successful", children = Array.Empty<object>() } },
                },
            },
        }),
        traceAnalyses = new[]
        {
            new
            {
                analysisId = "fixture-analysis",
                index = 0,
                surface = word,
                morphemes = word,
                morphs = new[]
                {
                    new { form = word, headword = word, gloss = "seeded gloss", category = "stem" },
                },
                projection = new { profile = "pangloss.parse-analysis", status = "recorded" },
            },
        },
    };

    /// <summary>
    /// Copies the fake into <paramref name="directory"/> and has that copy log each command it runs, so a
    /// test can tell that work reached this copy rather than some other parser.
    /// </summary>
    internal static string CopyRecordingInvocations(string directory) =>
        CopyWithSentinel(directory, RecordInvocationsSentinel);

    /// <summary>The commands a copy from <see cref="CopyRecordingInvocations"/> has run, in order.</summary>
    internal static IReadOnlyList<string> Invocations(string copiedExecutable)
    {
        var log = Path.Combine(Path.GetDirectoryName(copiedExecutable)!, InvocationsFileName);
        return File.Exists(log) ? File.ReadAllLines(log) : [];
    }

    /// <summary>
    /// How many word traces a recording copy has answered, on the cold <c>parse</c> command or on a resident
    /// <c>serve</c> session: a trace is one request whichever way it was served.
    /// </summary>
    internal static int TraceRequests(string copiedExecutable)
    {
        var log = Path.Combine(Path.GetDirectoryName(copiedExecutable)!, "_pangloss-serve-trace-requests.log");
        return Invocations(copiedExecutable).Count(command => command == "parse") +
            (File.Exists(log) ? File.ReadAllLines(log).Length : 0);
    }

    /// <summary>The <c>--stored-analyses</c> value of each grammar-health run a recording copy has answered.</summary>
    internal static IReadOnlyList<string> StoredAnalysesRequested(string copiedExecutable)
    {
        var log = Path.Combine(Path.GetDirectoryName(copiedExecutable)!, StoredAnalysesFileName);
        return File.Exists(log) ? File.ReadAllLines(log) : [];
    }

    /// <summary>Copies the fake, reporting <paramref name="version"/> and carrying bytes unique to it.</summary>
    internal static string CopyReportingVersion(string directory, string version)
    {
        var executable = Copy(directory);
        File.WriteAllText(Path.Combine(directory, "_fake-pangloss-version"), "pangloss " + version);
        // The key is the executable's bytes, so each reported version gets bytes of its own.
        File.AppendAllText(executable, "\n" + version);
        return executable;
    }

    /// <summary>Reads and caches the fake's version with a probe cap no loaded machine reaches, so a slow start never reads "unavailable".</summary>
    internal static string ReadVersion(string executable) =>
        SIL.Motif.Host.PanGloss.ParserExecutableIdentity.ReadVersion(executable, TimeSpan.FromMinutes(2));

    internal static string CopyWithWrongDescription(string candidateDirectory)
    {
        return CopyWithSentinel(candidateDirectory, WrongDescriptionFileName);
    }

    /// <summary>Copies the fake into <paramref name="directory"/> with a <c>--describe</c> that declares the traced serve <c>generate</c> op.</summary>
    internal static string CopyDeclaringServeGenerate(string directory) =>
        CopyWithSentinel(directory, "_fake-pangloss-serve-generate");

    /// <summary>Copies the fake into <paramref name="directory"/> with a <c>--describe</c> that declares the serve <c>effects</c> op as <paramref name="declared"/> (recorded from a real PanGloss) says.</summary>
    internal static string CopyDeclaringServeEffects(string directory, string declared)
    {
        var executable = Copy(directory);
        File.WriteAllText(Path.Combine(directory, "_fake-pangloss-serve-effects"), declared);
        return executable;
    }

    internal static string CopyWithSentinel(string candidateDirectory, string sentinel)
    {
        var executable = Copy(candidateDirectory);
        File.WriteAllText(Path.Combine(candidateDirectory, sentinel), string.Empty);
        return executable;
    }

    internal static string Copy(string candidateDirectory)
    {
        Directory.CreateDirectory(candidateDirectory);
        var sourceDirectory = Path.GetDirectoryName(ExecutablePath)!;
        // The whole build, not only pangloss.*: the SQLite statistics cache needs its own libraries beside it.
        foreach (var source in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(source).StartsWith('_')) continue;
            var target = Path.Combine(candidateDirectory, Path.GetRelativePath(sourceDirectory, source));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // A second copy into one directory must not rewrite an executable a parser it started still runs.
            if (IsSameFile(source, target)) continue;
            File.Copy(source, target, overwrite: true);
        }
        return Path.Combine(candidateDirectory, ExecutableFileName);
    }

    // The digest memo keys on parser bytes; the stamp names the folder, so later calls keep the identity.
    private static void GiveOwnBytes(string copiedExecutable)
    {
        if (HasOwnBytes(copiedExecutable)) return;
        var written = File.GetLastWriteTimeUtc(copiedExecutable);
        using (var executable = new FileStream(copiedExecutable, FileMode.Append, FileAccess.Write))
            executable.Write(OwnBytes(copiedExecutable));
        File.SetLastWriteTimeUtc(copiedExecutable, written);
    }

    private static byte[] OwnBytes(string executable) =>
        Encoding.UTF8.GetBytes("\nfake-parser-copy " + Path.GetFullPath(executable));

    private static bool HasOwnBytes(string executable) =>
        File.ReadAllBytes(executable).AsSpan().EndsWith(OwnBytes(executable));

    private static bool IsSameFile(string source, string target)
    {
        var existing = new FileInfo(target);
        if (!existing.Exists) return false;
        var original = new FileInfo(source);
        if (existing.LastWriteTimeUtc != original.LastWriteTimeUtc) return false;
        return existing.Length == original.Length ||
            (Path.GetFileName(target) == ExecutableFileName && HasOwnBytes(target) &&
                existing.Length == original.Length + OwnBytes(target).Length);
    }
}
