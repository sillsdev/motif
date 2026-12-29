# Hypothesis record

One record per hypothesis; one hypothesis per brief. It is written text: a comment on the issue while the work is open, and
the Proposal's Rationale once there is a Proposal. The verdict's decision also goes in the Guide section it changes.

| Field | Content |
|---|---|
| id | the issue it belongs to (`BI-<n>`) |
| pattern | the regularity, stated over forms, not a list of words |
| statement | the broadest statement that fits |
| mechanism | phonological rule or environment, then class, then feature, then exception, ad hoc last ([mechanism-ladder.md](mechanism-ladder.md)) |
| neighbour | `none-found` after the neighbour check, or the rules and issues widened or merged |
| predictions | 20 or more forms beyond the forms that suggested it |
| falsifier | the observation that would refute it (a control matching, an attested loss, a speaker rejecting a predicted form) |
| exceptions | expected, with the polarity: which side is default, and the number of objects tagged; a FieldWorks limitation (positive-only restriction forcing the majority to carry the tag) is recorded here |
| test | `rule-hypothesis-test` verdict, counts, controls, Trial losses and new readings |
| change, environment, host class, slot | the shape the neighbour check looks up (`change` is required, e.g. `d>r`) |
| size_delta | objects added (entries, allomorphs, variants, MSAs, tags, features, rules, environments), attested held-out types gained, ratio |
| word questions | the batch asked or queued, and answers |
| status | proposed, passed, failed, superseded |
| guide | the Guide id and section changed, or "none: reason" |
| proposal | Proposal id(s) |
| superseded by | the issue or Proposal whose hypothesis replaces this one |

After the answer key is known, add the four numbers of #185: whether the sealed loop reached the verdict, word questions
needed, objects and attested types before and after, and agent hours against the list alternative.

## When a list is right

A list is correct when a rule attempt is on record and FAILED its test, or the fact is lexical. Worked case:
CEB's mu- class (TAKESMU, 11,338 verbs) was not predictable from stem initial, final, last two letters, length,
hyphen or reduplication: best accuracy 0.826 against a 0.824 majority baseline. The class lives in the lexicon,
so a tag list is the principled answer. Contrast 25 hyphen variants of one shape added with no rule retry; the
earlier broad contraction rule had been measured and rejected, and the second 25 carried no new attempt.

## Contradiction guard

Before status `passed`, read the Guide and the issues for a ruling of opposite polarity or a different mechanism on the same
shape. A prior ruling that says "do not build X as an alternate; build the ordered rule" binds until a later
record says it replaces it.
