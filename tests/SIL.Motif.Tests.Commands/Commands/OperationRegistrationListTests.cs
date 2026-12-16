using System.Reflection;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Generator;
using SIL.Motif.Generator.Emit;
using SIL.Motif.Runner.Operations;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Registration runs from one generated list on first use, so the list has to name every file that registers kinds.</summary>
public sealed class OperationRegistrationListTests
{
    [Fact]
    public void CheckedInListMatchesTheRegisterMethodsInTheSource()
    {
        var repoRoot = RepoPaths.FindRepoRoot();
        var temp = Path.Combine(Path.GetTempPath(), "motif-registration-list", Guid.NewGuid().ToString("N"));
        try
        {
            var written = Assert.Single(OperationRegistrationCatalogWriter.WriteAll(repoRoot, temp));
            var fresh = File.ReadAllText(Path.Combine(temp, written.RelativePath)).Replace("\r\n", "\n");
            var checkedIn = File.ReadAllText(Path.Combine(repoRoot, written.RelativePath)).Replace("\r\n", "\n");
            Assert.True(fresh == checkedIn,
                "The operation registration list is stale: run `dotnet run --project src/SIL.Motif.Generator -- emit` and commit it.");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); }
            catch { /* best effort: a locked handle should not fail the test */ }
        }
    }

    [Fact]
    public void EveryRegisterMethodInTheRunnerIsInTheList()
    {
        var inAssembly = typeof(OperationRegistryBootstrap).Assembly.GetTypes()
            .Where(type => type.GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, Type.EmptyTypes) is not null
                && type.Namespace == typeof(OperationRegistryBootstrap).Namespace)
            .Select(type => type.Name)
            .Order(StringComparer.Ordinal)
            .ToList();
        var listed = OperationRegistrationCatalogWriter.Registrars(RepoPaths.FindRepoRoot()).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(listed, inAssembly);
    }

    [Fact]
    public void InitializeRegistersEveryHandlerKindWithTheParserAndTheSlotRegistry()
    {
        OperationRegistryBootstrap.Initialize();

        Assert.True(OperationHandlerRegistry.RegisteredKinds.Count > 300);
        Assert.All(OperationHandlerRegistry.RegisteredKinds, kind =>
        {
            Assert.True(OperationKindRegistry.IsKnown(kind), $"The parser does not know '{kind}'.");
            Assert.Contains(kind, OperationSlotRegistry.RegisteredKinds);
        });
    }
}
