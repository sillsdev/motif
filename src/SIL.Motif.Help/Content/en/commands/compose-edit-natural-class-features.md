# Edit a natural class's features

Stages a change to the feature values that define one natural class, so the class matches the phonemes that carry them. Use the closed input `{ "target": "<natural class ID>", "set": [ { "feature": "<ID>", "value": "<ID>" } ], "clear": [ "<feature ID>" ] }` with at least one of `set` and `clear`. A constraint on a feature the class already has takes the new value in place. The class must keep at least one constraint, because a feature class with none cannot condition an environment; define a new class instead of emptying one. A segment class has no feature constraints and is refused: change its members with [Edit a natural class](cmd:compose-edit-natural-class). Nothing touches the live project until Apply.

```sh
motif compose-edit-natural-class-features --project language.fwdata --draft classes \
  --intent '{"target":"<class-id>","set":[{"feature":"<place-id>","value":"<labial-id>"}]}'
```

The response lists the environments, rules and insertions that use the class (`RelatedObjects`); the change reaches each of them. Create a class by features with [Author a natural class](cmd:compose-author-natural-class) (`features`).

A feature class lists the phonemes that carry every feature value the class names; a phoneme that leaves a named feature unset is never listed as a member, because the parser drops parses that need it (the conformance rows `partial-inherited-output-target` `ndvd` and `ata`, `simultaneous-partial-segment-focus` `n`, and `archiphoneme-environment-surface-input` `Nka`). Such phonemes appear after the member lists as `underspecified after [x (feature)]`; analysis unifies but the parser resynthesizes and drops the mismatches (Machine `Input.cs` Matches, `Morpher.cs`). When the edit changes which phonemes the class lists, the reply also lists every rule that uses the class as a `class-user-rule` related object, with the members before and after in `where`, and adds a `warning-class-grows-into-other-classes` related object when the class now lists a phoneme another natural class also lists. Both are data, not refusals. The lists are bounded: at most six members are shown with a `+N more` count, at most twelve rules are listed, and a `class-report-truncated` entry says how many rules were left out and gives the `motif query objects` command that lists them all.
