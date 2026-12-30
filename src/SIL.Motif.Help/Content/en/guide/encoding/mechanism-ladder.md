# The mechanism ladder: which tool to try first

When a grammar parses wrong, pick the tightest mechanism FieldWorks gives you that explains the facts, and climb only when the lower one cannot. This page lists the mechanisms in that order, each with the lines of Black's own text that support it. Line numbers refer to `docs/parser-help/workflow/sources/black-flex-conceptual-intro-fulltext.txt`, H. Andrew Black, *A Conceptual Introduction to Morphological Parsing for FieldWorks Language Explorer*.

Black does not number a ladder. Two ends of the order are his words: ad hoc rules come last, "when one has used all the mechanisms provided by the parser to the best of one's ability" (lines 2734-2740 and 3936-3942), and between ad hoc rules the tightest comes first (lines 2754-2757 and 3971-3975). The order of the middle rungs is the order Motif asks you to try them in; each rung says what Black does state about it.

## The rungs

1. **Classify the affix and give it a category.** An unclassified affix is "relatively unconstrained as to where it can appear"; "the best solution, of course, is to classify the affix as being either inflectional or derivational" (2.1.1, lines 764-773). Templates and slots apply to a category and its nested categories, so the category hierarchy decides where each is tried (2.1.2.5, lines 1081-1107).
2. **Phonological rules and allomorph environments.** Sound-conditioned variation has a rung of its own, and Black gives two ways to encode it: "1. Give the underlying form along with a set of rules to create the surface forms; or 2. List the surface allomorphs and condition each one to appear in the appropriate surface environment" (3.1, lines 2892-2907). Consonant gradation, harmony and sandhi belong here, not on rung 6. The rule route is the item-and-process approach of the phonological rule-based parser (section 6.1, lines 4284-4299, and 6.1.2 for how to write the rules): rules apply in order from the underlying form to the surface form, and the default parser "does not handle phonological rules" (footnote 64, lines 4370-4371). Try a rule over natural classes first when one statement covers the alternation, and a listed allomorph with an environment when only a few forms differ; that preference is Motif's, since Black gives no rule for choosing. For an environment, give each allomorph the sounds around it with natural classes (3.1.3, lines 3108-3188). Allomorphs are ordered and their environments are disjunctive: each later allomorph inherits the negation of the earlier ones, so the last may need no environment (3.1.4, lines 3189-3204).
3. **Inflection classes, inflection features and stem names**, when the variation is lexical or grammatical rather than phonological. Table 9 (2.1.2.8, lines 1613-1636) separates inflection classes from inflection features. A stem form chosen by the word's inflection features takes a stem name; Black says to use one "to control stem allomorphy that is dependent not on phonological issues, but on the presence of certain inflection features" (3.7.1, lines 3744-3747). See [stem names](guide:encoding/stem-names). For an affix form chosen by features, see 3.7.2 (line 3754).
4. **Exception features.** When the affix and stem are classified correctly and "a morphological parser will find combinations of stem and affix that are simply incorrect", tag the affix and the stems it may attach to (2.1.6, lines 2171-2176 and 2208-2213). Black calls them not true features but productivity restrictions (footnote 30, lines 2245-2248). An affix with several must find all of them on the stem (lines 2242-2255). They are not available for unclassified affixes (lines 2211-2213).
5. **Separate templates or entries.** When a category needs more than one template instead of one template with optional slots, section 2.1.2.3 (lines 940-1047) works the case. Clitics are a separate morpheme type: when several are written together as one word, only one may be marked as clitic and the others as proclitic or enclitic, in order (2.3, lines 2729-2732).
6. **Ad hoc rules, last.** A morpheme-oriented rule (2.4, lines 2734-2781) or an allomorph-oriented rule (3.10, lines 3936-3975). Use the tightest constraint that works, then record what you learned: "if not, then try the somewhere case; if that does not work, then try the anywhere case" (lines 3971-3975). A group of ad hoc rules with a common theme "may be a hint as to what is really happening and may lead you to discover a linguistically-motivated way to model them" (2.4.2, lines 2782-2789; 3.10.2, lines 4044-4050): go back down the ladder.

## Faithful before fast

Choose the analysis that represents the language, even when the parser does more work. If a correct rule is slow, keep it and report it to PanGloss. Black's text lets speed decide in only a few places:

- **The evidence does not choose.** If it is not clear whether a full reduplication is a prefix or a suffix, he suggests a suffix: "this will probably be more efficient for the parser" (3.2.1, lines 3303-3304).
- **A null allomorph the analysis does not need.** It can make the parser run rather slowly, so avoid it; but use it "if having a null allomorph is indeed the best analysis" (4.1.1, lines 4078-4080).
- **A limit or context the language already meets.** Set MaxNulls to the "maximum number of null allomorphs a legitimate word could have" (4.1.1, lines 4123-4126), keep DelReapps small (lines 4817-4819), and name a sound that is always there in a rule's context (lines 5173-5174).

A word the parser can no longer finish is a lost word, not a slow one.

## When the grammar must differ from the language

Sometimes FieldWorks "just does not happen to provide the appropriate linguistic mechanism to model the phenomenon correctly" (2.4.2, lines 2787-2788). Make every such exception explicit. In the Guide section's **Decisions**, write:

1. **The language does:** the real pattern.
2. **The grammar represents it as:** what you built instead.
3. **Because:** the limit, with its issue, or the section of Black that supports it.
4. **Words affected:** which words parse wrongly or not at all, or "none known".
5. **Ends when:** what would let you model it properly.

## Cost, and what Black does not say

- Black gives no number for how many ad hoc rules or exception features are too many, and no rule for choosing between a rule and a list of forms. Motif's measures and Trials fill that gap; name a Black section only for what his text says.

## Record the rung

A hypothesis names the rung it used and the rungs it tried, with the result of each (in the Proposal's Rationale; see [set a Proposal's Rationale](cmd:proposal%20rationale)). Write down the rungs you rejected and why, so the next reader does not retry them.
