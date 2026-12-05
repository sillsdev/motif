using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

/// <summary>A Dry Run of an environment create or edit prints each context phoneme's letters beside its label.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class EnvironmentLetterNoteTests : IDisposable
{
    private readonly LcmCache _cache;

    public EnvironmentLetterNoteTests(PristineProjectFixture pristine) => _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    // Two phonemes share the label 'i'; only the letters differ, as an independent vowel and a vowel sign do.
    private IPhPhoneme AddPhoneme(string label, string vernacular, string? other = null)
    {
        IPhPhoneme phoneme = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var set = _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.FirstOrDefault();
            if (set is null)
            {
                set = _cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                _cache.LangProject.PhonologicalDataOA.PhonemeSetsOS.Add(set);
            }
            phoneme = _cache.ServiceLocator.GetInstance<IPhPhonemeFactory>().Create();
            set.PhonemesOC.Add(phoneme);
            phoneme.Name.set_String(_cache.DefaultAnalWs, label);
            var code = _cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
            phoneme.CodesOS.Add(code);
            code.Representation.set_String(_cache.DefaultVernWs, vernacular);
            if (other is not null) code.Representation.set_String(_cache.DefaultAnalWs, other);
        });
        return phoneme;
    }

    private static EnvironmentContext Phoneme(IPhPhoneme phoneme) => new(Phoneme: CanonicalId.FromGuid(phoneme.Guid));

    private IReadOnlyList<string> Warnings(IReadOnlyList<OperationEnvelope> operations) =>
        ScratchDryRun.Of(_cache, new Proposal(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null,
                operations.ToArray())).ExpectedEffects
            .Where(effect => effect.Field == "dryRunWarning").Select(effect => effect.After["warning"]).ToArray();

    [Fact]
    public void ACreatedEnvironmentPrintsTheLettersOfEachPhonemeBesideItsLabel()
    {
        var independent = AddPhoneme("i", "i", "\u0b87");
        var sign = AddPhoneme("i", "\u0bbf");
        var operations = AuthorEnvironmentComposer.Build(_cache,
            new AuthorEnvironmentIntent("after sign", [Phoneme(sign)], [Phoneme(independent)]));

        var note = Assert.Single(Warnings(operations), item => item.Contains("phoneme letters beside labels", StringComparison.Ordinal));

        Assert.Contains("'after sign'", note, StringComparison.Ordinal);
        Assert.Contains("left 'i' [letters '\u0bbf']", note, StringComparison.Ordinal);
        Assert.Contains("right 'i' [letters 'i' / '", note, StringComparison.Ordinal);
        Assert.Contains("\u0b87", note, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEditedEnvironmentPrintsTheLettersToo()
    {
        var one = AddPhoneme("a", "a");
        var two = AddPhoneme("u", "u");
        IPhEnvironment existing = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            existing = _cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
            _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(existing);
            existing.StringRepresentation = SIL.LCModel.Core.Text.TsStringUtils.MakeString("/ a _ a", _cache.DefaultVernWs);
        });
        var id = CanonicalId.FromGuid(existing.Guid);
        var edit = EditEnvironmentComposer.Build(_cache,
            new EditEnvironmentIntent(id, "/ a _ a", [Phoneme(two)], null));

        var note = Assert.Single(Warnings(edit), item => item.Contains("phoneme letters beside labels", StringComparison.Ordinal));

        Assert.Contains("left 'u' [letters 'u']", note, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEnvironmentOfBoundariesAndClassesPrintsNoLetters()
    {
        var operations = AuthorEnvironmentComposer.Build(_cache,
            new AuthorEnvironmentIntent("word start", [new EnvironmentContext(Boundary: "word")], []));

        Assert.DoesNotContain(Warnings(operations), item => item.Contains("phoneme letters beside labels", StringComparison.Ordinal));
    }

    [Fact]
    public void QueryObjectsShowsEachPhonemesLettersAndNothingForOtherObjects()
    {
        var independent = AddPhoneme("i", "i", "\u0b87");
        var sign = AddPhoneme("i", "\u0bbf");

        var rows = new SIL.Motif.Commands.Queries.Subjects.GrammarObjectSubjectReaders(_cache)
            .Objects(new HashSet<string> { "id", "class", "label", "graphemes" }).ToArray();

        string? Letters(IPhPhoneme phoneme) => rows.Single(row => row.Id == CanonicalId.FromGuid(phoneme.Guid).Value)
            .Values["graphemes"]?.GetValue<string>();
        Assert.Equal("\u0bbf", Letters(sign));
        Assert.StartsWith("i / ", Letters(independent), StringComparison.Ordinal);
        Assert.Contains("\u0b87", Letters(independent), StringComparison.Ordinal);
        Assert.All(rows.Where(row => row.Values["class"]!.GetValue<string>() != "phoneme"), row => Assert.Null(row.Values["graphemes"]));
    }
}
