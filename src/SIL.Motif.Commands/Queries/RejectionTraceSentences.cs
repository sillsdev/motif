namespace SIL.Motif.Commands.Queries;

/// <summary>One sentence per stable reason code PanGloss records, so no front end invents a cause from a code.</summary>
public static class RejectionTraceSentences
{
    private static readonly Dictionary<string, string> ByReason = new(StringComparer.Ordinal)
    {
        ["invalid_shape"] = "The word's shape is not valid for this grammar, so the parser did not search.",
        ["lookup_completed"] = "The lexical lookup finished and produced root candidates.",
        ["lookup_no_seed"] = "The lexical lookup found no root for this spelling.",
        ["lookup_features"] = "A root was found, but its features did not unify with what the parse required.",
        ["required_mpr_features"] = "A required morphosyntactic-rule feature was not present on the root.",
        ["excluded_mpr_features"] = "An excluded morphosyntactic-rule feature was present on the root.",
        ["required_stem_name"] = "The stem name the rule requires was not the root's.",
        ["excluded_stem_name"] = "The stem name the rule excludes was the root's.",
        ["root_not_viable"] = "The root candidate could not start a valid analysis.",
        ["required_slot_unfilled"] = "A required template slot was left unfilled.",
        ["required_slot_uncoverable"] = "This template can't produce this word: its required slot holds no rule for any of the word's affixes.",
        ["applicable_templates_not_applied"] = "An applicable affix template was not applied.",
        ["nonfinal_template_last"] = "A template that is not final came last in the word.",
        ["remaining_rules_in_stratum"] = "Morphology did not complete the rules the stratum still required.",
        ["remaining_analyzed_rules"] = "Morphology did not complete the rules the analysis still required.",
        ["bound_root"] = "The root is bound and cannot stand as a word.",
        ["surface_mismatch"] = "The surface the parser built differs from the surface requested.",
        ["template_ineligible"] = "The template did not apply to this candidate.",
        ["optional_slot_skipped"] = "An optional template slot was skipped.",
        ["nonpartial_rule_prohibited_after_final_template"] = "A nonpartial rule is not allowed after a final template.",
        ["nonpartial_rule_required_after_nonfinal_template"] = "A nonpartial rule was required after a nonfinal template.",
        ["environment"] = "A required environment did not match.",
        ["pattern_no_output"] = "A rule's pattern matched but produced no output.",
        ["pattern_no_match"] = "A rule's pattern did not match.",
        ["equivalent_history"] = "This history merged into an equivalent one already kept.",
        ["applied"] = "The rule applied.",
        [CompoundNonheadNotRoot] = "A compounding split's first member is not a root allomorph, so HermitCrab dropped it.",
        ["lexical_family_replacement"] = "A compatible lexical-family entry replaced the rule's result.",
        ["max_application_count"] = "A rule reached its maximum number of applications.",
        ["allomorph_cooccurrence"] = "An allomorph co-occurrence restriction excluded this candidate.",
        ["allomorph_not_applicable"] = "The allomorph did not apply to this candidate.",
        ["morpheme_cooccurrence"] = "A morpheme co-occurrence restriction excluded this candidate.",
        ["allomorph_blocked"] = "An earlier allomorph of the same morpheme was eligible and blocked this one.",
        ["disjunctive_allomorph"] = "A disjunctive allomorph was already chosen.",
        ["head_pattern"] = "A compounding rule's head pattern did not match the head member.",
        ["nonhead_pattern"] = "A compounding rule's non-head pattern did not match the non-head member.",
        ["head_productivity_features"] = "A compounding rule's head productivity restriction blocked the rule: the head lacks the MPR features it requires.",
        ["nonhead_productivity_features"] = "A compounding rule's non-head productivity restriction blocked the rule: the non-head lacks the MPR features it requires.",
        ["head_required_syntactic_features"] = "A compounding rule's head features do not unify with the syntactic features the rule requires.",
        ["nonhead_required_syntactic_features"] = "A compounding rule's non-head features do not unify with the syntactic features the rule requires.",
        ["required_syntactic_features"] = "A required syntactic feature was not present.",
        ["obligatory_syntactic_features"] = "An obligatory syntactic feature was not present.",
        ["required_pos"] = "The required category was not present.",
        ["realizational_syntactic_clash"] = "Realizational features clashed with the syntactic features.",
        ["no_generation_seed"] = "No root seed could start this generation.",
        ["prefilter_rejected"] = "A prefilter rejected the candidate.",
        ["environment_unmet"] = "None of the environments the allomorph declares is met.",
        ["validity_rejected"] = "A validity check with no code of its own refused the word.",
        ["path_cap"] = "The search abandoned this path because a count or size cap was reached; the grammar did not reject it.",
        ["budget"] = "The search abandoned this path because its work allowance or deadline was spent; the grammar did not reject it.",
        [CutUnattributed] = "BUG INDICATOR: a ceiling stopped this row and no recording site named the path it cut. "
            + "Report it to PanGloss with the word and the caps; it is not a grammar finding.",
    };

    /// <summary>The observation PanGloss records, once per compounding subrule and word, for splits whose first member is no root.</summary>
    public const string CompoundNonheadNotRoot = "compound_nonhead_not_root";

    /// <summary>The reason PanGloss records when a ceiling stopped a row and no site named the path it cut.</summary>
    public const string CutUnattributed = "cut_unattributed";

    /// <summary>The sentence for a reason; an unlisted reason still reads as a stop, naming only its code.</summary>
    /// <param name="reason">The reason code.</param>
    /// <param name="kind">The event kind: <c>reject</c>, <c>observe</c> or <c>cut</c>.</param>
    public static string For(string reason, string kind)
    {
        var text = ByReason.TryGetValue(reason, out var known)
            ? known
            : $"The parser recorded '{reason}', which Motif has no sentence for.";
        return kind == "observe" ? text + " This is an observation, not a stop." : text;
    }
}
