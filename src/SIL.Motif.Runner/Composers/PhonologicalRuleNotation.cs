using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SIL.LCModel;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Writes a phonological rule as one line of text, <c>input → output / left _ right</c>, for a reader who wants to see what a
/// rule says before and after an edit. A regular rule with several right-hand sides writes every case, each as its own
/// <c>input → output / left _ right</c>, joined by <c>; </c>. An empty input or output is <c>∅</c>, a natural class is
/// <c>[abbreviation]</c>, a word boundary is <c>#</c>, a morpheme boundary is <c>+</c>, a repeated context is <c>x*</c>, <c>x+</c>,
/// <c>(x)</c> or <c>x{min,max}</c>, and an alpha constraint on a class follows it as <c>{+feature}</c> or <c>{-feature}</c>.
/// The text is read from the stored rule, so it needs no intent shape the composers can express.
/// </summary>
public static class PhonologicalRuleNotation
{
    private const string Empty = "∅";

    /// <summary>The rule as text; a metathesis rule writes its structural description, and any other rule its class name.</summary>
    public static string Render(IPhSegmentRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var input = Sequence(rule.StrucDescOS);
        if (rule is IPhRegularRule regular)
        {
            if (regular.RightHandSidesOS.Count == 0) return $"{input} → ?";
            return string.Join("; ", regular.RightHandSidesOS.Select(rhs =>
                $"{input} → {Sequence(rhs.StrucChangeOS)}{Environment(rhs.LeftContextOA, rhs.RightContextOA)}"));
        }
        if (rule is IPhMetathesisRule)
            return $"metathesis {input}";
        return $"{rule.ClassName} {input}";
    }

    private static string Environment(IPhPhonContext? left, IPhPhonContext? right)
    {
        var l = Context(left);
        var r = Context(right);
        return l.Length + r.Length == 0 ? string.Empty : $" / {(l.Length == 0 ? string.Empty : l + " ")}_{(r.Length == 0 ? string.Empty : " " + r)}";
    }

    private static string Sequence(IEnumerable<IPhPhonContext> contexts)
    {
        var text = string.Join(" ", contexts.Select(Context).Where(item => item.Length > 0));
        return text.Length == 0 ? Empty : text;
    }

    private static string Context(IPhPhonContext? context) => context switch
    {
        null => string.Empty,
        IPhSequenceContext sequence => string.Join(" ", sequence.MembersRS.Select(Context)),
        IPhIterationContext iteration => Iteration(iteration),
        IPhSimpleContextSeg { FeatureStructureRA: { } phoneme } => Phoneme(phoneme),
        IPhSimpleContextNC { FeatureStructureRA: { } naturalClass } classContext => NaturalClass(naturalClass) + Constraints(classContext),
        IPhSimpleContextBdry { FeatureStructureRA: { } marker } => Boundary(marker),
        _ => $"<{context.ClassName}>",
    };

    private static string Iteration(IPhIterationContext iteration)
    {
        var member = Context(iteration.MemberRA);
        return (iteration.Minimum, iteration.Maximum) switch
        {
            (0, -1) => member + "*",
            (1, -1) => member + "+",
            (0, 1) => $"({member})",
            (var minimum, -1) => $"{member}{{{minimum},}}",
            (var minimum, var maximum) => $"{member}{{{minimum},{maximum}}}",
        };
    }

    private static string Phoneme(IPhPhoneme phoneme)
    {
        var code = phoneme.CodesOS.Select(item => Spelling(item.Representation, item.Cache.DefaultVernWs)).FirstOrDefault(text => text is not null);
        return (code ?? Label(phoneme.Name) ?? phoneme.Guid.ToString("D")).Replace("\u25CC", string.Empty);
    }

    private static string NaturalClass(IPhNaturalClass naturalClass)
    {
        var label = naturalClass.Abbreviation.BestAnalysisAlternative?.Text;
        if (string.IsNullOrWhiteSpace(label) || label == "***") label = naturalClass.Name.BestAnalysisAlternative?.Text;
        return $"[{(string.IsNullOrWhiteSpace(label) || label == "***" ? naturalClass.Guid.ToString("D") : label)}]";
    }

    private static string Constraints(IPhSimpleContextNC context)
    {
        var builder = new StringBuilder();
        foreach (var constraint in context.PlusConstrRS) builder.Append("{+").Append(Feature(constraint)).Append('}');
        foreach (var constraint in context.MinusConstrRS) builder.Append("{-").Append(Feature(constraint)).Append('}');
        return builder.ToString();
    }

    private static string Feature(IPhFeatureConstraint constraint) =>
        constraint.FeatureRA?.Name.BestAnalysisAlternative?.Text ?? constraint.Guid.ToString("D");

    private static string Boundary(IPhTerminalUnit marker)
    {
        if (marker.Guid == LangProjectTags.kguidPhRuleWordBdry) return "#";
        if (marker.Guid == LangProjectTags.kguidPhRuleMorphBdry) return "+";
        var code = marker.CodesOS.Select(item => Spelling(item.Representation, item.Cache.DefaultVernWs)).FirstOrDefault(text => text is not null);
        return code ?? Label(marker.Name) ?? marker.Guid.ToString("D");
    }

    // The default vernacular spelling, else any stored one; LibLCM's "***" stands for none.
    private static string? Spelling(IMultiUnicode representation, int ws)
    {
        var text = representation.get_String(ws)?.Text;
        if (string.IsNullOrEmpty(text))
            text = representation.AvailableWritingSystemIds.Select(id => representation.get_String(id)?.Text).FirstOrDefault(item => !string.IsNullOrEmpty(item));
        return string.IsNullOrEmpty(text) || text == "***" ? null : text;
    }

    private static string? Label(IMultiUnicode name)
    {
        var text = name.BestAnalysisAlternative?.Text;
        return string.IsNullOrWhiteSpace(text) || text == "***" ? null : text;
    }
}
