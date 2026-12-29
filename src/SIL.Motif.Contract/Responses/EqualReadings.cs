using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Contract.Query.Readings;

namespace SIL.Motif.Contract.Responses;

/// <summary>
/// Readings equal in everything the parser reports about them are one reading. Every reading Motif counts or compares
/// is read through here; the parser's own output files keep every copy.
/// </summary>
/// <remarks>
/// Equal means the same morphs in the same order (form, grammatical info, inflection type and guessed string) and the
/// same identity read from the project (entry, sense, features). A query parse also reports where each morph sits and
/// in which slot, and those are compared where they are read.
/// </remarks>
public static class EqualReadings
{
    /// <summary>Equality of two parsed analyses.</summary>
    public static IEqualityComparer<ParseAnalysis> Analyses { get; } = new AnalysisComparer();

    /// <summary>Equality of two readings as the readings queries see them.</summary>
    public static IEqualityComparer<WordReading> Words { get; } = new WordComparer();

    /// <summary>The first of each set of equal readings, in order.</summary>
    /// <returns>
    /// <paramref name="readings"/> itself and null positions when none repeats; otherwise the readings kept and where
    /// each stood in <paramref name="readings"/>, for a list that runs in step with them.
    /// </returns>
    internal static (IReadOnlyList<T> Readings, IReadOnlyList<int>? Positions) Once<T>(IReadOnlyList<T> readings,
        IEqualityComparer<T> equality, Func<T, IReadOnlyList<T>, T> merge) where T : notnull
    {
        if (readings is null || readings.Count < 2) return (readings!, null);
        var copies = new Dictionary<T, List<T>>(equality);
        var positions = new List<int>(readings.Count);
        for (var index = 0; index < readings.Count; index++)
        {
            if (copies.TryGetValue(readings[index], out var held)) held.Add(readings[index]);
            else
            {
                copies[readings[index]] = [readings[index]];
                positions.Add(index);
            }
        }
        return positions.Count == readings.Count
            ? (readings, null)
            : (positions.Select(index => merge(readings[index], copies[readings[index]])).ToArray(), positions);
    }

    internal static ParseAnalysis Merge(ParseAnalysis kept, IReadOnlyList<ParseAnalysis> copies) =>
        ShownMorphs.Union(copies.Select(copy => copy.Occurrences)) is { } all ? kept with { Occurrences = all } : kept;

    internal static WordReading Merge(WordReading kept, IReadOnlyList<WordReading> copies) =>
        ShownMorphs.Union(copies.Select(copy => copy.Occurrences)) is { } all ? kept with { Occurrences = all } : kept;

    private sealed class AnalysisComparer : IEqualityComparer<ParseAnalysis>
    {
        public bool Equals(ParseAnalysis? left, ParseAnalysis? right) => ReferenceEquals(left, right) ||
            left?.Morphs is not null && right?.Morphs is not null && left.Morphs.SequenceEqual(right.Morphs) &&
            object.Equals(left.Signature, right.Signature) &&
            (left.MorphemeAcceptance ?? []).SequenceEqual(right.MorphemeAcceptance ?? []);

        // The Signature is built on first read, so it is left out of the hash and read only for equal morphs.
        public int GetHashCode(ParseAnalysis reading) =>
            (reading.Morphs ?? []).Aggregate(0, (hash, morph) => HashCode.Combine(hash, morph));
    }

    private sealed class WordComparer : IEqualityComparer<WordReading>
    {
        private static (string, string, string?, string?, string, string?) Reported(ReadingMorph morph) =>
            (morph.Form, morph.Msa, morph.InflType, morph.GuessedString, morph.Text, morph.Slot);

        private static IEnumerable<MorphSpan> Spans(ReadingMorph morph) => (morph.Place as MorphPlace.Placed)?.Spans ?? [];

        private static bool Same(ReadingMorph left, ReadingMorph right) =>
            Reported(left) == Reported(right) && Spans(left).SequenceEqual(Spans(right));

        public bool Equals(WordReading? left, WordReading? right) => ReferenceEquals(left, right) ||
            left is not null && right is not null && left.Morphs.Count == right.Morphs.Count &&
            left.Morphs.Zip(right.Morphs, Same).All(same => same) &&
            left.Signature == right.Signature && left.Identity == right.Identity;

        public int GetHashCode(WordReading reading) => reading.Morphs.Aggregate(
            HashCode.Combine(reading.Signature, reading.Identity), (hash, morph) => HashCode.Combine(hash, Reported(morph)));
    }
}
