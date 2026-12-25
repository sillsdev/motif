# Reparent an inflection class

Move an existing inflection class, with its subclasses, under another class of the same part of speech, or back to the top level of its part of speech.

```sh
motif compose-edit-inflection-class-parent --project language.fwdata --draft ceb-d005 \
  --intent '{"class":"<class-id>","parent":"<parent-class-id>"}'
```

`class` and `parent` are required and the intent is closed. `parent` is a class id, or `null` for the top level.

The class keeps its identity, name, stems and affix restrictions. A restriction to a parent class admits all its subclasses, so this is how FieldWorks says "all classes except X": leave X top-level, create one parent P (`compose-author-inflection-class`), move every other class under P with this command, restrict the affix to P with `compose-edit-affix-inflection-classes`, and set a default class under P with `compose-edit-part-of-speech-inflection-class-default` so unclassed stems qualify. FieldWorks has no negated class, so an `exclude` field is refused. The full recipe is `docs/parser-help/workflow/inflection-classes-all-except.md`.

The command refuses, and changes nothing, when:

- the class or the parent does not exist, or the ids name other kinds of object;
- the parent already owns the class, is the class itself, or is one of its own subclasses;
- the parent belongs to another part of speech.

The Dry Run lists the old and new owner's classes before and after, and warns when a class-restricted affix would leave unclassed stems of its part of speech with no default class. It also names every object whose class reach changes: the allomorphs and derivational From classes restricted to a class that gains or loses the moved class and its subclasses, and the stems, derivational output classes and part of speech defaults inside the moved subtree that different affixes now reach. Each group gives a count and five examples with ids; the warning's preview lists every object.

Use this editor through the CLI. Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects before Finalize; nothing touches the live project until Apply.
