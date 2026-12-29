using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Snapshotting;

// LibLCM throws an index error when every sentence goes while a tag or chart cell runs across two of them.
internal sealed class TagBlocksChangeException(CanonicalId paragraph, CanonicalId spanning, string name, string words)
    : ProposalRefusalException(RefusalCodes.TextTagBlocksChange, FailureReason.Refused,
        $"Paragraph {paragraph.Value} cannot be changed like this: {spanning.Value} ({name}, on \"{words}\") runs across two " +
        "sentences, and LibLCM fails when both go. Nothing was applied. Remove that tag or chart cell in FieldWorks first.",
        new Dictionary<string, string> { ["paragraph"] = paragraph.Value, ["tag"] = spanning.Value })
{
    public static TagBlocksChangeException? Find(Exception failure, LcmCache cache, RemovedSegmentEffects.Snapshot before)
    {
        if (failure.StackTrace?.Contains("AnalysisAdjuster", StringComparison.Ordinal) != true) return null;
        foreach (var paragraph in before.Paragraphs)
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(paragraph.Id, out var item) ||
                item is not IStTxtPara now || (now.Contents?.Text ?? "") == paragraph.Contents)
                continue;
            var spanning = before.Texts.SelectMany(text => text.Items).FirstOrDefault(entry => entry.SpanningIn == paragraph.Id);
            if (spanning is not null)
                return new TagBlocksChangeException(CanonicalId.FromGuid(paragraph.Id), CanonicalId.FromGuid(spanning.Id),
                    spanning.Name, spanning.Words);
        }
        return null;
    }
}
