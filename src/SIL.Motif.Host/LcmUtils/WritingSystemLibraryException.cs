namespace SIL.Motif.Host.LcmUtils;

/// <summary>ICU or SLDR could not start, so nothing that reads a language tag can run.</summary>
public sealed class WritingSystemLibraryException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
