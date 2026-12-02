using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

/// <summary>The text of <c>query corpus screen</c>: the statement, the backend and grammar identity, the frequency bands and the undecided words by reason.</summary>
internal static class ScreenText
{
    internal static string Render(CorpusScreenResponse screen)
    {
        string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
        var text = new StringBuilder();
        text.Append(screen.Statement).Append('\n');
        text.Append(CultureInfo.InvariantCulture,
            $"Backend: {screen.Backend}. Grammar: {screen.Grammar.Kind} {screen.Grammar.Digest}. Corpus: {screen.CorpusDigest}. Parser: {screen.ParserIdentity}.\n");
        text.Append(CultureInfo.InvariantCulture,
            $"Taken {screen.TakenUtc}{(screen.BaselineDigest is null ? "" : $" at Baseline {screen.BaselineDigest}")}; parse {(screen.Reused ? "reused from the cache" : "run now")}, {screen.Seconds:0.#} s.\n");
        text.Append("By frequency (tokens in the Texts), word types may parse / cannot parse / undecided:\n");
        foreach (var band in screen.Bands)
            text.Append(CultureInfo.InvariantCulture, $"  {band.Band,-6} {N(band.Types.MayParse),9} / {N(band.Types.CannotParse),9} / {N(band.Types.Undecided),9}   tokens {N(band.Tokens.MayParse)} / {N(band.Tokens.CannotParse)} / {N(band.Tokens.Undecided)}\n");
        foreach (var reason in screen.UndecidedByReason)
            text.Append(CultureInfo.InvariantCulture, $"Undecided, {reason.Reason}: {N(reason.Types)} types, {N(reason.Tokens)} tokens\n");
        foreach (var note in screen.Notes) text.Append(note).Append('\n');
        return text.ToString().TrimEnd('\n');
    }
}
