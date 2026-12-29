# Delete a Text

Deletes one Text and the wordforms only it held.

```sh
motif compose-delete-text --project language.fwdata --draft cleanup \
  --intent '{"text": "<text-id>", "expectedTitle": "<title>"}'
```

`text` and `expectedTitle` are required and the intent is closed. `motif texts list` shows ids and titles.

An agent may compose and Dry Run the deletion, but only a person may Apply it, whatever the Text holds (`apply.text-delete-needs-person`). The Dry Run warns of this once for each Text, with counts of the work that goes (`dry-run.text-delete`). Apply takes a restore point, which undoes it.

The Dry Run shows the title, Source, Description, Genres and the number of paragraphs and words, then counts and the first ten of each: media files, time-aligned segments, speakers, translations, notes, tags, charts, records linking to the Text, and analyses and glosses nobody has judged on the wordforms that go. Its effect lists every id that goes. It also lists the wordforms kept and why, and the words in no Text any more. Links written inside notes and definitions are not searched.

A wordform is kept when it stands in another Text or another Text spells it, when a person has an opinion on an analysis of it or on its spelling, or when Motif's assistant approves or disapproves an analysis of it. Deleting a Text marks no word to parse, and a word in a declared gate or gold set stays in it.

It refuses, changing nothing, a Text Motif wrote (withdraw its decisions through `word-decision import`) and a Text any saved Selection names; compose, the Dry Run and Apply all check.

In FieldWorks: Texts & Words, Interlinear Texts, delete the Text, then Word Analyses to delete the words it leaves.
