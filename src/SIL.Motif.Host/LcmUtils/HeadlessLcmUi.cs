// Adapted from languageforge-lexbox's FwDataMiniLcmBridge/LcmUtils/LcmUi.cs (SIL Global, MIT License).

using System.Collections.Concurrent;
using System.ComponentModel;
using SIL.LCModel;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>
/// Non-interactive <see cref="ILcmUI"/> for a headless host. There is no user to prompt, so
/// destructive/ambiguous decisions fail loudly (<see cref="NotImplementedException"/>) rather than
/// silently guessing. Errors remain available to the caller after background work completes.
/// </summary>
public class HeadlessLcmUi(ISynchronizeInvoke synchronizeInvoke) : ILcmUI
{
    private readonly ConcurrentQueue<Exception> _reportedErrors = new();

    /// <summary>Rejects reported LibLCM errors, pinned by `ABackendWriteFailureDoesNotReturnASuccessfulSave`.</summary>
    internal void ThrowReportedErrors()
    {
        if (_reportedErrors.TryPeek(out var error))
            throw new IOException("LibLCM reported an error; the project cannot be treated as saved. " +
                "Discard this cache and reload the saved project. " + error.Message, error);
    }

    public void DisplayCircularRefBreakerReport(string msg, string caption)
    {
        InvocationOutput.Notice(NoticeKinds.Warning, msg);
    }

    /// <summary>Refuses a conflicted save, because neither answer is safe without a person.</summary>
    /// <remarks>
    /// LibLCM asks this when a foreign peer committed between this process's read and its save. Answering
    /// <c>true</c> reverts to the saved state and lets <c>Save</c> return normally, so the caller is told
    /// its work landed when it was discarded; answering <c>false</c> keeps changes LibLCM has already
    /// judged unreconcilable. A headless process has neither a person to ask nor standing to pick, so it
    /// fails where the caller can see it. Pinned by
    /// `AConflictingSaveFailsLoudlyRatherThanSilentlyDiscardingTheWork`.
    /// </remarks>
    public bool ConflictingSave() =>
        throw new NotSupportedException(
            "A conflicting save needs a decision this headless host cannot make: another writer changed " +
            "the project since it was read.");

    public bool ConnectionLost()
    {
        throw new NotImplementedException();
    }

    public FileSelection ChooseFilesToUse()
    {
        throw new NotImplementedException();
    }

    public bool RestoreLinkedFilesInProjectFolder()
    {
        throw new NotImplementedException();
    }

    public YesNoCancel CannotRestoreLinkedFilesToOriginalLocation()
    {
        throw new NotImplementedException();
    }

    public void DisplayMessage(MessageType type, string message, string caption, string helpTopic)
    {
        if (type == MessageType.Error) _reportedErrors.Enqueue(new IOException(caption + ": " + message));
        InvocationOutput.Notice(type == MessageType.Error ? NoticeKinds.Error : NoticeKinds.Warning, $"{type}: {message}");
    }

    public void ReportException(Exception error, bool isLethal)
    {
        _reportedErrors.Enqueue(error);
        InvocationOutput.Notice(NoticeKinds.Error, $"Got exception: {error.GetType()}: {error.Message}\n{error}");
    }

    public void ReportDuplicateGuids(string errorText)
    {
        InvocationOutput.Notice(NoticeKinds.Warning, "Duplicate GUIDs: " + errorText);
    }

    public bool Retry(string msg, string caption)
    {
        InvocationOutput.Notice(NoticeKinds.Warning, msg);
        return true;
    }

    public bool OfferToRestore(string projectPath, string backupPath)
    {
        return false;
    }

    public void Exit()
    {
        InvocationOutput.Notice(NoticeKinds.Info, "Exiting");
    }

    public ISynchronizeInvoke SynchronizeInvoke => synchronizeInvoke;

    public DateTime LastActivityTime => DateTime.Now;
}
