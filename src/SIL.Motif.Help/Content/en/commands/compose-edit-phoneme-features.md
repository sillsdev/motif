# Set a phoneme's features

Stages feature values on one phoneme that exists. Use the closed input `{ "target": "<phoneme ID>", "set": [ { "feature": "<ID>", "value": "<ID>" } ], "clear": [ "<feature ID>" ] }` with at least one of `set` and `clear`. A feature the phoneme already has takes the new value in place, a feature it lacks gains a specification, and a phoneme with no feature structure gets one. A value that does not belong to its feature, a feature named in both lists, a `clear` of a feature the phoneme does not have, and a change that alters nothing are refused. Nothing touches the live project until Apply.

```sh
motif compose-edit-phoneme-features --project language.fwdata --draft features \
  --intent '{"target":"<phoneme-id>","set":[{"feature":"<place-id>","value":"<labial-id>"}]}'
```

The features come from [Author a phonological feature](cmd:compose-author-phonological-feature). To give a new phoneme its features at the start, put `features` in [Author a phoneme](cmd:compose-author-phoneme) instead. A feature class lists the phonemes that carry every feature value it names: a phoneme that leaves a named feature unset is never listed as a member, because the parser drops parses that need it (the conformance rows `partial-inherited-output-target` `ndvd` and `ata`, `simultaneous-partial-segment-focus` `n`, and `archiphoneme-environment-surface-input` `Nka`). Such phonemes appear after the member lists as `underspecified after [x (feature)]`; analysis unifies but the parser resynthesizes and drops the mismatches (Machine `Input.cs` Matches, `Morpher.cs`). An archiphoneme is a phoneme like any other, so it can take features too (guide archiphonemes).

Features and values created earlier in the same Draft are available. In a [batch](cmd:compose-batch), a particular value from a multi-value feature can be named as `@identity:values:slash`; across calls use `lookup:phonological-feature:identity` and `lookup:phonological-feature-value:identity|slash`. No positional value selection is inferred.

When the edit moves the phoneme in or out of a feature-defined natural class, the reply lists every rule that uses that class as a `class-user-rule` related object, with the class's members before and after in `where`, the same entry a phoneme merge gives. If the phoneme now joins a class that another natural class also lists it in, the reply adds a `warning-class-grows-into-other-classes` related object for the grown class. Both are data, not refusals; the edit is staged either way. The report is bounded: at most six members per list with a `+N more` count, at most twelve rules, and a `class-report-truncated` entry with the `motif query objects` command for the rest.
