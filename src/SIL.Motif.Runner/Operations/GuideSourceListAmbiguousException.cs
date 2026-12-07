using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using System.Collections.Generic;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Several lists are named "Guide Sources" and none has the derived guid, so a source cannot be written to one of them. Raised at
/// Apply when the list became ambiguous after staging, for example by Send/Receive; the person step is in the refusal catalog.
/// </summary>
public sealed class GuideSourceListAmbiguousException(string message)
    : ProposalRefusalException(RefusalCodes.GuideSourceListAmbiguous, FailureReason.Refused, message, new Dictionary<string, string>());
