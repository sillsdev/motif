using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;

namespace SIL.Motif.Commands.Answers;

/// <summary>An Answer refused for a stable reason, so a caller reads its code and not its words.</summary>
internal sealed class AnswerRefusal(string code, FailureReason reason, string message, IReadOnlyDictionary<string, string>? facts = null)
    : ProposalRefusalException(code, reason, message, facts ?? new Dictionary<string, string>());
