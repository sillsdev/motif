using System.Security.Cryptography;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// The Evaluate verbs ask the parser about a captured Baseline and record nothing: the project store file is the same
/// bytes after each one, so they can open it read-only.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class EvaluateVerbsLeaveTheStoreUnchangedTests : IDisposable
{
    private const string Word = "sagd";
    private readonly PristineProjectFixture _pristine;
    private readonly string _managedRoot =
        MachineScope.Scratch("SIL.Motif.EvaluateVerbs", Guid.NewGuid().ToString("N"));

    public EvaluateVerbsLeaveTheStoreUnchangedTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_managedRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string StoreHash(string fwDataPath)
    {
        var store = Path.Combine(Path.GetDirectoryName(fwDataPath)!,
            Path.GetFileNameWithoutExtension(fwDataPath) + ".motif.db");
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(store)));
    }

    private string Captured()
    {
        var path = _pristine.CopyProjectFile();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _managedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        return path;
    }

    private static FakeInvoker Refusing() => new()
    {
        Respond = _ => new PanGlossOutcome.Unavailable("no parser in this test"),
    };

    private static void Unchanged(string path, Action verb)
    {
        var before = StoreHash(path);
        verb();
        Assert.Equal(before, StoreHash(path));
    }

    [Fact]
    public void WordTraceLeavesTheStoreBytesUnchanged()
    {
        var path = Captured();
        Unchanged(path, () => WordTraceQuery.Query(new WordTraceRequest(path, Word),
            new PanGlossTracer(Refusing()), CancellationToken.None));
    }

    [Fact]
    public void WhyNotLeavesTheStoreBytesUnchanged()
    {
        var path = Captured();
        Unchanged(path, () => WhyNotQuery.Explain(new WhyNotRequest(path, Word, [SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_pristine.Seed.FirstEntryId).ToString()]), Refusing(), CancellationToken.None));
    }

    [Fact]
    public void RejectionTraceLeavesTheStoreBytesUnchanged()
    {
        var path = Captured();
        Unchanged(path, () => RejectionTraceQuery.Parse(new ParseTraceRequest(path, Word), Refusing(), CancellationToken.None));
    }

    [Fact]
    public void WhyLostLeavesTheStoreBytesUnchanged()
    {
        var path = Captured();
        Unchanged(path, () => WhyLostQuery.Compare(
            new WhyLostRequest(path, Word, "proposal/00000000000000000000000000"), Refusing(), CancellationToken.None));
    }

    [Fact]
    public void FormsExplainLeavesTheStoreBytesUnchanged()
    {
        var path = Captured();
        Unchanged(path, () => FormsExplainQuery.Explain(new FormsExplainRequest(path, "no-such-morpheme", []), "/nonexistent/pangloss",
            CancellationToken.None));
    }

    [Fact]
    public void EachVerbOnAProjectWithNoStoreCreatesNone()
    {
        var path = _pristine.CopyProjectFile();
        var store = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".motif.db");
        Assert.False(File.Exists(store));
        var refused = WordTraceQuery.Query(new WordTraceRequest(path, Word), new PanGlossTracer(Refusing()), CancellationToken.None);
        Assert.Equal("wordtrace.no-baseline", refused.Refusal!.Code);
        Assert.False(File.Exists(store));
    }
}
