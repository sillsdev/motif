# Merge entries

Merge one entry into another so the two become one entry. Use it when two entries are the same word, for example a duplicate left by an import or a spelling variant that is better kept as an alternate form. It is FieldWorks' Merge Entry, run by LibLCM's own entry merge, with one deliberate difference: LibLCM joins forms of one kind, text and morph type whatever their inflection classes or environments, and gives the joined form the union of both forms' classes and environments. A form with no class or environment, which fits every stem, gains the other form's and becomes restricted to them, and a restricted form can gain more and widen. Motif joins forms only when they are true duplicates (below).

```sh
motif compose-merge-lexical-entries --project language.fwdata --draft duplicates \
  --intent '{"entry":"<entry-to-merge-id>","into":"<entry-that-stays-id>"}'
```

`entry` and `into` are required, `mergeDuplicateSenses` is optional, and the intent is closed. The entry named by `entry` ceases to exist; the entry named by `into` stays.

What the merge does, as FieldWorks does it with no text lost, except for the form rule below:

- The senses, grammatical info (analyses) and alternate forms of the merged entry are added to the entry that stays.
- When the two lexeme forms differ in text, the merged entry's lexeme form becomes an alternate form of the entry that stays; when they are equal in text, they become one form only if they are true duplicates (below); otherwise the merged entry's lexeme form becomes an alternate form and both forms stay.
- Every reference to the merged entry, such as a variant, complex form, lexical relation or parser analysis, points at the entry that stays. References between the two entries themselves are dropped, because an entry cannot refer to itself.
- Forms become one only when they are true duplicates: the same kind of form, text, morph type, inflection classes, environments, stem name (on a stem form) and every other field of the form. Forms with equal text that differ in any of those stay as separate forms, each keeping its own inflection classes and environments; FieldWorks' Merge Entry would join them into one form with the union of the classes and environments, restricting a form that had none. Equal analyses become one.
- Merged forms become alternate forms (allomorphs) of one entry, and the parser uses only the first allomorph that fits a stem, so a stem that takes two of the forms loses readings. Do not merge entries whose forms a stem must alternate between.
- Text fields that differ are joined; a field that only the merged entry has is copied.

Add `"mergeDuplicateSenses":true` to merge the senses the merge would leave duplicated in the same Draft. After the entry merge, each sense of the merged entry that is a true duplicate of a sense of the entry that stays (the same analysis by LibLCM's `EqualsMsa`, gloss and definition) is merged into it with `compose-merge-senses`, so the entry that stays has one sense where it had two and `query readings` shows no sense-ambiguity group for them. The Dry Run lists each sense pair, and `duplicateSensesLeft` names each sense of the merged entry that duplicates another sense but was not paired (for example a third copy), so none is left unseen. A sense that is not a true duplicate stays as its own sense. The two steps stay separate in LibLCM, which never absorbs a sense when it merges entries.

The command refuses, and changes nothing, when `entry` and `into` are the same entry or when either id is not an entry. Different lexeme-form classes and morph types are allowed, as in FieldWorks. When their text differs, even a stem merged into an affix keeps its form as an alternate form of the surviving entry.

The Dry Run lists, under `keptApart`, each pair of equal-text forms it kept apart, with the ids of the two forms and the names of the fields that differ (for example `InflectionClasses` or `PhoneEnv`). It also lists the merged entry's headword, forms, senses, analyses and entry references and the entry they join. Entry text in every writing system, including custom fields, is bound to the Dry Run; editing it afterward requires a fresh Dry Run. The preview shows the merged entry leaving the lexicon.

When the merge puts forms of two entries into one entry, Hermit Crab tries them in order and uses only the first that fits, unless neighbouring forms carry identical environments and inflection classes (free variants; Black, Parsing Conceptual Introduction, 3.1.4 and 4.1.2). A Dry Run warning names each pair of forms that do not free-fluctuate and that one stem of the Baseline's parse uses both of, with the number of such stems and up to five examples with a word each: that stem loses the later reading after the merge. The check reads the Baseline's parse, so a project with no Baseline parse gets a warning saying the merge was not checked. FieldWorks' Merge Entry gives no such warning. Keep the entries separate, or give the two forms the same environments and inflection classes and list them next to each other.

Use this editor through the CLI or the matching MCP tool, which only stages. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects before Finalize; only a person can Apply the Proposal.
