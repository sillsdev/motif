using System.Collections.Generic;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// A section number names a section in two Guide lists, as Send/Receive can leave, so a write by that number cannot tell which is meant.
/// The coded refusal is the one <c>guide show</c> gives; name the section by its canonical id instead.
/// </summary>
public sealed class GdrSectionAmbiguousException(string message)
    : ProposalRefusalException(RefusalCodes.GdrAmbiguous, FailureReason.Refused, message, new Dictionary<string, string>());
