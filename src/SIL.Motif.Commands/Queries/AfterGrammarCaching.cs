using SIL.Motif.Host.PanGloss;
using System.Reflection;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Commands.Queries;

/// <summary>What <see cref="ProposalAfterGrammar"/> keeps between calls, and the identities its key is built from.</summary>
/// <param name="ParserIdentity">Names the parser binary, so a new parser never reads an older parser's entry.</param>
/// <param name="BuildIdentity">Names the Motif build that applies the plan.</param>
/// <param name="MaxBytes">The byte cap on all entries.</param>
/// <param name="MaxEntries">The entry cap.</param>
/// <param name="Clock">The clock that orders use, or null for the system clock.</param>
internal sealed record AfterGrammarCaching(string ParserIdentity, string BuildIdentity,
    long MaxBytes = AfterGrammarCache.DefaultMaxBytes, int MaxEntries = AfterGrammarCache.DefaultMaxEntries,
    Func<DateTime>? Clock = null)
{
    /// <summary>The located parser's content digest and this build's module ids; read once per process, on first use.</summary>
    internal static AfterGrammarCaching Default => _default.Value;

    private static readonly Lazy<AfterGrammarCaching> _default = new(() =>
    {
        var parser = PanGlossExecutable.TryLocate();
        string parserIdentity;
        try { parserIdentity = parser is null ? "no-parser" : BatchInvocationEvidence.DigestFile(parser); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            parserIdentity = "unreadable-parser";
        }
        return new AfterGrammarCaching(parserIdentity, BuildIdentityOfThisProcess());
    });

    /// <summary>Module ids of every <c>SIL.*</c> assembly reached from this one, and the LCModel version.</summary>
    private static string BuildIdentityOfThisProcess()
    {
        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var pending = new Stack<Assembly>();
        pending.Push(typeof(ProposalAfterGrammar).Assembly);
        while (pending.Count > 0)
        {
            var assembly = pending.Pop();
            if (!found.TryAdd(assembly.GetName().Name!, assembly.ManifestModule.ModuleVersionId.ToString("N"))) continue;
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is not { } name || !name.StartsWith("SIL.", StringComparison.Ordinal) || found.ContainsKey(name))
                    continue;
                try { pending.Push(Assembly.Load(reference)); }
                catch (Exception exception) when (exception is IOException or BadImageFormatException)
                {
                    found[name] = "unloadable";
                }
            }
        }
        var lcm = typeof(SIL.LCModel.LcmCache).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.Join(',', found.Select(pair => pair.Key + "=" + pair.Value)) + ";lcm=" + lcm;
    }
}
