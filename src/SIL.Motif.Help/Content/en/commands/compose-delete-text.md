# Delete a Text

Deletes one Text and the wordforms only it held.

```sh
motif compose-delete-text --project language.fwdata --draft cleanup \
  --intent '{"text": "<text-id>", "expectedTitle": "<title>"}'
```

`text` and `expectedTitle` are required and the intent is closed. `motif texts list` shows ids and titles.

The Dry Run lists, with ids, a person's work that goes (translations, notes, chosen analyses, tags and charts), the wordforms removed, the wordforms kept and why, the words in no Text any more, and the links cleared from the Notebook, the Guide and Sources. A choice made by the parser or by Motif's assistant is no person's work. A wordform is kept when it stands elsewhere, a person has an opinion on an analysis of it or on its spelling, or Motif's assistant approves one. Deleting a Text marks no word to parse, and a word in a declared gate or gold set stays in it.

It refuses, changing nothing, a Text Motif wrote (withdraw its decisions through `word-decision import`) and a Text the saved Selection names. A person may Apply the deletion; an agent's Apply is refused when a person's work is in the Text. Apply takes a restore point, which undoes it.

In FieldWorks: Texts & Words, Interlinear Texts, delete the Text, then Word Analyses to delete the words it leaves.
