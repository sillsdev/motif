# Merge a phoneme into another

Use this command when two phonemes are really one sound that the language writes two ways, such as a vowel written `u` and `o`, or a Tamil vowel sign and its independent vowel. The first phoneme (the source) is merged into the second (the target). A FieldWorks phoneme owns a list of codes, so one phoneme with several codes is the ordinary shape and the parser reads every one of them: the source's codes, in every writing system, are added to the target's list after its own, every use of the source then names the target, and the source is removed. Use `compose-edit-phoneme` instead to add a spelling no phoneme has yet, and `compose-retire-phoneme` to remove a phoneme nothing uses.

```sh
motif compose-merge-phoneme --project language.fwdata --draft sounds \
  --intent '{"source":"<phoneme-id-to-remove>","target":"<phoneme-id-to-keep>"}'
```

The intent has exactly `source` and `target`. To merge many pairs, put one intent per pair in a `compose-batch` call; each pair is independent.

What changes and what does not:

- The target keeps its identity, its features and its natural classes. The source's features are discarded with it. Check them before you merge.
- A code of the source is added to the target in each writing system where the target has no equal spelling. A spelling the target already has in a writing system is dropped there (the Tamil sign and the independent vowel both written `ā` in `ta-Latn` become one `ā`), and a code left with no spelling is dropped whole. The Dry Run lists `codes-moved` and `codes-dropped` with the writing system of each.
- A natural class that lists the source lists the target instead, and never lists it twice. A class the source filled alone now holds the target.
- A rule or affix process context that names the source names the target, so a rule input, output or environment keeps its place. An inserted-phonemes step names the target in the same position.
- An environment is text of codes. It keeps its text and stays valid, because the source's codes now belong to the target. An environment typed from contexts is repointed like a rule context.
- The Dry Run lists each repointed natural class, rule, environment and affix process in `relatedObjects`. Its `newlyMetRules` lists each rule whose input or environment names the target or a segment- or feature-based natural class that matches the target but not the source (feature-based classes are checked statically by feature subsumption): after the merge the rule also fires on what used to be the source's words, so judge each one. Its `uncheckedRules` (`ruleId`, `ruleName`, `reason`) lists only the rules the merge could not check statically because their input or an environment uses a feature-based natural class with alpha feature variable constraints or unsupported/incomplete feature specifications; check those by hand. Both fields are absent when empty.
- When a natural class that listed the source now lists the target, the reply lists every rule that uses that class as a `class-user-rule` related object, with the class's members before and after in `where`. If the target is also a member of another natural class, the reply adds a `warning-class-grows-into-other-classes` related object for the grown class: its `where` names each such phoneme and the other classes that list it, and its name counts the rules that use the grown class. The warning is data, not a refusal; the merge is staged either way. It reports which phonemes the classes list and which rules name the class, and says nothing about how a parser treats the rule, so read each listed rule.

Refusal messages begin with a stable name:

- `phoneme-merge-same`: the source and the target are one phoneme.
- `phoneme-not-in-inventory`: a phoneme is not in the first phoneme set.
- `phoneme-merge-nothing-to-move`: the source has no spelling to move.
- `phoneme-merge-code-conflict`: a spelling of the source also belongs to a third phoneme or a boundary. Fix the spelling with `compose-edit-phoneme` first.
- `phoneme-merge-insert-twice`: an inserted-phonemes step holds both phonemes, so it would hold the target twice, which the step cannot.
- `phoneme-merge-unsupported-use`: the source is held by something the merge cannot repoint. It names the object.

To take a merge back, apply `compose-split-phoneme`. The command stages operations in a Draft and does not change the saved FieldWorks project. Dry Run and Trial the Proposal, then Finalize it for a person to review and Apply.
