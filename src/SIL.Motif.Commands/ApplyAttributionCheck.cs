using System.Linq;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Model.AppliedLog;

namespace SIL.Motif.Commands;

/// <summary>The one check every Apply front door makes of the actor's message before it reads or changes anything.</summary>
public static class ApplyAttributionCheck
{
    /// <summary>Why <paramref name="attribution"/> cannot be applied with by <paramref name="actor"/>, or <see langword="null"/> when it can.</summary>
    public static Refusal? Refusal(Actor actor, ApplyAttribution? attribution, bool force = false)
    {
        attribution ??= new ApplyAttribution();
        if (actor.IsAgent && force)
            return new Refusal(RefusalCodes.ApplyAutonomousForce, FailureReason.InvalidArgument,
                "An autonomous Apply never forces past Readiness. Drop --force, or resolve the Readiness reasons.", null);
        var message = attribution.Message?.Trim();
        if (actor.IsAgent && string.IsNullOrEmpty(message))
            return new Refusal(RefusalCodes.ApplyMessageRequired, FailureReason.InvalidArgument,
                "An autonomous Apply needs a --message saying what it did and why. Add one and apply again.", null);
        if (message is not null &&
            (message.Length > AppliedLogFormat.MaxDescriptionLength || message.Any(char.IsControl)))
            return new Refusal(RefusalCodes.ApplyMessageInvalid, FailureReason.InvalidArgument,
                $"The message must be one line of at most {AppliedLogFormat.MaxDescriptionLength} characters.", null);
        return null;
    }
}
