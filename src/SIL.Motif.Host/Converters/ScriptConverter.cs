using Icu;
using Icu.Normalization;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Host.Converters;

/// <summary>The converter id names no ICU transliterator this installation has.</summary>
public sealed class UnknownConverterException : Exception
{
    /// <summary>Names the id that no transliterator answers to.</summary>
    public UnknownConverterException(string id, Exception? inner = null)
        : base($"'{id}' is not an ICU transliterator id this installation knows, such as Tamil-Latin.", inner) =>
        Id = id;

    /// <summary>The id as given.</summary>
    public string Id { get; }
}

/// <summary>
/// One ICU transliterator, run forward, that turns the text of one writing system into the text of another. Text goes in and
/// comes out in NFC, the same input always gives the same output, and no reverse conversion exists: ICU's reverse
/// transliterator is not total (கொண்டு becomes koṇṭu and koṇṭu comes back as கொஂடு), so a script form is
/// stored, never regenerated.
/// </summary>
/// <remarks>
/// A converter is named by its ICU id, as FieldWorks names one in Bulk Edit, Transduce (ADR 0037). The id is an ICU transliterator id such as <c>Tamil-Latin</c> or <c>Devanagari-Latin</c>, or a compound such as
/// <c>Tamil-Latin; Latin-ASCII</c>. A transliterator instance is not thread safe, so one call runs at a time.
/// </remarks>
public sealed class ScriptConverter : IDisposable
{
    private readonly object _gate = new();
    private readonly Transliterator _transliterator;
    private readonly Normalizer2 _nfc;

    private ScriptConverter(string id, Transliterator transliterator, Normalizer2 nfc)
    {
        Id = id;
        _transliterator = transliterator;
        _nfc = nfc;
    }

    /// <summary>The transliterator id this converter runs.</summary>
    public string Id { get; }

    /// <summary>Opens the transliterator named by <paramref name="id"/>.</summary>
    /// <exception cref="UnknownConverterException">No transliterator answers to the id.</exception>
    public static ScriptConverter Open(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new UnknownConverterException(id ?? string.Empty);
        var trimmed = id.Trim();
        FwDataProjectLoader.Init();
        try
        {
            // The ICU data is staged by Init above, so the normalizer is made here, never by a static initialiser that could run first.
            return new ScriptConverter(trimmed, Transliterator.CreateInstance(trimmed),
                Normalizer2.GetInstance(null, "nfc", Normalizer2.Mode.COMPOSE));
        }
        catch (Exception exception) when (exception is not UnknownConverterException)
        {
            throw new UnknownConverterException(trimmed, exception);
        }
    }

    /// <summary>Converts <paramref name="text"/>; a null or empty input gives an empty string.</summary>
    public string Convert(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var input = _nfc.Normalize(text);
        string output;
        lock (_gate) output = _transliterator.Transliterate(input);
        return _nfc.Normalize(output);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate) _transliterator.Dispose();
    }
}
