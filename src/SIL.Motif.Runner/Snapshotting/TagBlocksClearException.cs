using System.Collections.Generic;
using System.Linq;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Snapshotting;

// LibLCM throws an index error when it clears a paragraph that has a text tag across two sentences.
internal sealed class TagBlocksClearException(CanonicalId paragraph, CanonicalId tag, string name, string words)
    : ProposalRefusalException(RefusalCodes.TextTagBlocksClear, FailureReason.Refused,
        $"Paragraph {paragraph.Value} cannot be cleared: its text tag {tag.Value} ({name}, on \"{words}\") runs across two " +
        "sentences, and LibLCM fails on that. Nothing was applied. Remove the tag in FieldWorks, then make the change again.",
        new Dictionary<string, string> { ["paragraph"] = paragraph.Value, ["tag"] = tag.Value })
{
    public static TagBlocksClearException? Find(LcmCache cache, IReadOnlyList<RemovedSegmentEffects.Paragraph> before)
    {
        foreach (var paragraph in before)
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(paragraph.Id, out var item) ||
                item is not IStTxtPara { Contents.Length: 0 })
                continue;
            if (paragraph.Annotations.FirstOrDefault(entry => entry.SpansSentences) is { } tag)
                return new TagBlocksClearException(CanonicalId.FromGuid(paragraph.Id), CanonicalId.FromGuid(tag.Id),
                    tag.Name, tag.Words);
        }
        return null;
    }
}
