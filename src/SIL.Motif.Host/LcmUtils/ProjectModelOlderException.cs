using SIL.LCModel;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>
/// A project was last saved by an older FieldWorks model and this open may not upgrade it. Opening would rewrite the file, and an
/// upgraded project cannot be opened by an older FieldWorks.
/// </summary>
public sealed class ProjectModelOlderException(string fwDataPath)
    : LcmInitializationException(
        $"The project '{Path.GetFileName(fwDataPath)}' was saved by an older FieldWorks and needs upgrading. Open it once in FieldWorks, then run this command again.");
