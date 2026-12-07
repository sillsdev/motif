namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The kind of a source is not one Motif names.</summary>
    public const string GuideSourceKindUnknown = "guide-source.kind-unknown";
    /// <summary>A source lacks a field its kind needs, such as the repository and revision of an analyser.</summary>
    public const string GuideSourceFieldMissing = "guide-source.field-missing";
    /// <summary>A title or field of a source is empty, spans lines or is too long.</summary>
    public const string GuideSourceInvalid = "guide-source.invalid";
    /// <summary>A source of that kind and title is already in the list, in the Baseline or in the pending changes.</summary>
    public const string GuideSourceExists = "guide-source.exists";
    /// <summary>No source has the id or title given.</summary>
    public const string GuideSourceNotFound = "guide-source.not-found";
    /// <summary>Several sources share the title given; name one by id.</summary>
    public const string GuideSourceAmbiguous = "guide-source.ambiguous";

    /// <summary>Several lists are named "Guide Sources" and none is the one Motif makes.</summary>
    public const string GuideSourceListAmbiguous = "guide-source.list-ambiguous";
}
