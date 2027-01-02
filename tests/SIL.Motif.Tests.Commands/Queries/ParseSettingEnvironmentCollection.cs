using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>
/// Serializes tests that mutate process-wide parser environment variables (such as <c>HC_RSL</c>)
/// so concurrent tests reading them cannot fail closed.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ParseSettingEnvironmentCollection
{
    public const string Name = "parse-setting-environment";
}

/// <summary>Tests that verify <c>HC_RSL</c> disables <see cref="CheckBeforeCache"/> without racing parallel tests.</summary>
[Collection(ParseSettingEnvironmentCollection.Name)]
public sealed class CheckBeforeCacheHcRslTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("check-before-hc-rsl-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void CheckBeforeCacheFailsClosedWhenHcRslIsSet()
    {
        using var rootHook = CheckBeforeCache.TestRoot.Set(Path.Combine(_root, "cache"));
        using var digestHook = CheckBeforeCache.TestGrammarDigest.Set(_ => "sha256:guard-grammar");
        using var identityHook = CheckBeforeCache.TestParserIdentity.Set((_, _) => ("sha256:parser-guard", "0.50.0"));
        var project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(project, "synthetic project marker");
        var limits = new TrialLimits(TimeSpan.FromSeconds(10), ParserWorkLimit.Default);

        Assert.NotNull(CheckBeforeCache.TryResolveKey(project, project, "pangloss", limits, LowercasePass.None, CancellationToken.None));
        using (TestProcessEnvironment.Set("HC_RSL", "1"))
            Assert.Null(CheckBeforeCache.TryResolveKey(project, project, "pangloss", limits, LowercasePass.None, CancellationToken.None));
    }
}
