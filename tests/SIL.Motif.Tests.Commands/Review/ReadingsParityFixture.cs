using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed partial class TrialReadingDeltaTests
{
    /// <summary>The Trial job every readings parity test reads.</summary>
    internal const string ParityJob = "job/00000000-0000-0000-0000-0000000000a4";

    /// <summary>
    /// One Trial whose delta has every kind of row a manifest set holds: a lost, a changed, a gained, a doubled and an upper-case word,
    /// a sense change onto a created sense, and Readings an entry merge only renamed.
    /// </summary>
    internal static string PublishParityTrial(string project)
    {
        var addedSense = new ReadingSignature([Morph(1, 504, 2, 3)]);
        var resolved = new ReadingSignature([Morph(1, 21, 2, 3)]);
        var ambiguous = new ReadingSignature([Morph(1, 0, 2, 3, candidates: [21, 504])]);
        var withFeature = new ReadingSignature([Morph(2, 22, 4, 5, features:
            [Feature(ReadingFeatureRole.Inflection, [504], [9, 8])])]);
        var operations = new object[]
        {
            new { operationId = CanonicalId.Mint("operation/").Value, kind = "lexical/lexEntry/createSenses", entityId = G(504), after = new { } },
            Merge(11, 12),
        };
        var proposal = "";
        Change(project, (database, located) => proposal = ProposalCompareExports.AddTrial(database, located,
        [
            new("pata", [], []) { BeforeSignatures = [], AfterSignatures = [addedSense] },
            new("kata", [], []) { BeforeSignatures = [resolved], AfterSignatures = [ambiguous] },
            new("Lost", [], []) { BeforeSignatures = [Sig(1)], AfterSignatures = [] },
            new("changed", [], []) { BeforeSignatures = [Sig(3), Sig(3)], AfterSignatures = [withFeature] },
            new("doubled", [], []) { BeforeSignatures = [Sig(5)], AfterSignatures = [Sig(5), Sig(6)] },
            new("same", [], []) { BeforeSignatures = [Sig(8)], AfterSignatures = [Sig(8)] },
            Swap("a", StemAffix(21, 11, 900002, 111, 211, Plural), StemAffix(21, 12, 900002, 112, 212, Plural)),
            Swap("b", StemAffix(22, 11, 900002, 111, 211, Plural), StemAffix(22, 12, 900002, 112, 212, Plural)),
        ], operations: operations, entryMerges: AbsorbAll(), jobId: ParityJob));
        Change(project, (database, located) => ProposalCompareExports.RecordCurrentBaseline(database, located));
        return proposal;
    }

    /// <summary>Records another Baseline, so the Trial's before side is no longer the current one.</summary>
    internal static void MoveBaseline(string project) =>
        Change(project, (database, located) => ProposalCompareExports.RecordCurrentBaseline(database, located, 'b'));

    /// <summary>A Trial whose only change is one lost word, with no sense change.</summary>
    internal static string PublishNoSenseChangeTrial(string project)
    {
        var proposal = "";
        Change(project, (database, located) => proposal = ProposalCompareExports.AddTrial(database, located,
            [new("Lost", [], []) { BeforeSignatures = [Sig(1)], AfterSignatures = [] }], jobId: ParityJob));
        Change(project, (database, located) => ProposalCompareExports.RecordCurrentBaseline(database, located));
        return proposal;
    }
}
