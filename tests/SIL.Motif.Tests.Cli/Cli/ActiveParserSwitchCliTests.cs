using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>An agent switches a project to HC by running exactly the commands the warning prints.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ActiveParserSwitchCliTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-parser-switch-");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void AnAgentSwitchesAProjectWhoseSourceHasNoPathWithThePrintedCommands()
    {
        var path = pristine.CopyProjectFile();
        AddGuideSectionAndPathlessSource(path);
        var printed = Regex.Matches(ActiveParserWarning.For("XAmple", path)!, "`motif ([^`]+)`")
            .Select(match => match.Groups[1].Value).Where(command => !command.StartsWith("guide list", StringComparison.Ordinal))
            .Where(command => command != "new").ToArray();
        Assert.Equal(8, printed.Length);
        string? proposalId = null;

        foreach (var command in printed)
        {
            var start = CliProcess.CreateStartInfo(_root, null, false);
            start.Environment["MOTIF_AUTONOMOUS"] = "1";
            var arguments = Split(command.Replace("<section-id>", "GDR-1", StringComparison.Ordinal)
                .Replace("<proposalId>", proposalId ?? "<proposalId>", StringComparison.Ordinal));
            // A test starts no detached runner, so the queued work runs in this command.
            if (arguments[0] is "dry-run" or "baseline" or "apply") arguments.Add("--no-background");

            var result = CliInProcess.Run(start, [.. arguments]);

            Assert.True(result.ExitCode == 0, command + "\n" + result.Output + result.Error);
            if (arguments[0] == "new")
                proposalId = Regex.Match(result.Output, @"proposalId: (\S+)").Groups[1].Value;
        }

        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.Contains("<ActiveParser>HC</ActiveParser>", cache.LangProject.MorphologicalDataOA.ParserParameters);
    }

    // Splits as a POSIX shell does for the two quote characters the printed commands use.
    private static List<string> Split(string command)
    {
        var arguments = new List<string>();
        var token = new StringBuilder();
        var quote = '\0';
        foreach (var character in command + " ")
        {
            if (quote != '\0')
            {
                if (character == quote) quote = '\0';
                else token.Append(character);
            }
            else if (character is '"' or '\'') quote = character;
            else if (character != ' ') token.Append(character);
            else if (token.Length > 0)
            {
                arguments.Add(token.ToString());
                token.Clear();
            }
        }
        return arguments;
    }

    // A published project keeps its Sources with their local paths cleared, so the path is emptied after the create.
    private static void AddGuideSectionAndPathlessSource(string path)
    {
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCacheForWrite(path, lease);
        var langProject = CanonicalId.FromGuid(cache.LangProject.Guid);
        var source = CanonicalId.Mint();
        OperationEnvelope[] operations =
        [
            new(CanonicalId.Mint(), GdrSectionOperationKinds.Create, entityId: CanonicalId.Mint(), target: langProject,
                after: JsonSerializer.SerializeToElement(new
                {
                    id = "GDR-1", title = "Parser", ws = "en", listEntity = CanonicalId.Mint().Value,
                })),
            new(CanonicalId.Mint(), ScriptureSourceOperationKinds.Create, entityId: source, target: langProject,
                after: JsonSerializer.SerializeToElement(new
                {
                    id = "WORDS", name = "Published words", versification = "English", context = "", kind = "corpus",
                    path = "words.txt", listEntity = CanonicalId.Mint().Value,
                })),
            new(CanonicalId.Mint(), ScriptureSourceOperationKinds.SetPath, target: source,
                after: JsonSerializer.SerializeToElement(new { path = "" })),
        ];
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "test").ApplyAndCaptureEffect(cache, operation, []);
        });
        loader.Save(cache);
    }
}
