using SIL.LCModel;

namespace SIL.Motif.Host.LcmUtils;

/// <summary>
/// A project was last saved by an older FieldWorks model. No Motif open upgrades it, because that rewrites the file and
/// an upgraded project cannot be opened by an older FieldWorks.
/// </summary>
public sealed class ProjectModelOlderException(string fwDataPath)
    : LcmInitializationException(
        $"The project '{Path.GetFileName(fwDataPath)}' was saved by an older FieldWorks. Open this project once in FieldWorks first, then run this command again.");
