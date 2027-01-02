# Edit a natural class

Use this command when a segment class contains a sound it should not contain, or needs one additional member. It stages identity-based member edits in a Draft.

```sh
motif compose-edit-natural-class --project language.fwdata --draft <name> \
  --intent '{"target":"<classId>","expectedMembers":["<phonemeId>","<phonemeId>"],"members":["<phonemeId>"]}'
```

The closed intent names an existing segment natural class and gives its exact current and requested distinct phoneme identities (`expectedMembers`, `members`), a guarded rename and/or abbreviation change (`writingSystem`, `expectedName`/`name`, `expectedAbbreviation`/`abbreviation`), or any combination. When member lists are given, both must be nonempty, the current list must still match, and every requested phoneme must belong to this project's first phoneme set. Duplicate names or abbreviations across natural classes are refused. Changing the effective abbreviation rewrites `[oldAbbrev]` to `[newAbbrev]` in every environment string that references it in the same Draft and lists each rewritten environment as `environment-rewritten` in `RelatedObjects`; if any matching environment cannot be rewritten cleanly, the edit is refused without staging anything. The class keeps its identity and subtype; a feature class cannot be converted in place.

Renaming a natural class's `name` alone changes no parse reading and needs no Trial. Member edits and abbreviation changes still need a Dry Run and a bounded Trial.

The response lists rewrite rules, environments and natural-class insertions that still use the class. Those references keep using the edited class. If only some users should follow a new definition, create a separate class and use `compose-relink-natural-class` for the intended users. Finish the Draft, inspect its Dry Run, and run a bounded Trial on the corrected form and a productive held-out form. Nothing touches the live project until Apply.

Only members the edit adds are checked for a usable vernacular code. A member the class already holds and the edit leaves alone never blocks the edit, even when it has no code. The response then carries a warning of kind `natural-class-member-without-code` naming the phoneme and the class, and `grammar-check` reports it as `grammar.natural-class-member-without-code`. Adding a phoneme with no code is refused with that phoneme's name and identity; its `Next:` is `compose-edit-phoneme` with `--intent '{"target":"<phonemeId>","add":[{"representation":"ny"}]}'`.

FieldWorks behaviour: the parser's loader skips a phoneme with no code (`HCLoader.cs:2729-2736`, logging an invalid phoneme) and drops the whole segment class, silently (`HCLoader.cs:2851-2862`). Rules still load. An allomorph environment that uses the class is invalid (`HCLoader.cs:1270-1274`), so that allomorph (or affix-process allomorph) is dropped, and a reduplication form that uses the class is refused (`HCLoader.cs:1530`). PanGloss does the same. FieldWorks issue LT-22930 asks for a warning. So the warning matters even though the edit is allowed: the class does nothing in the parser until the phoneme has a code or leaves the class.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.
