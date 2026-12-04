# Author an affix slot

Use this command when the existing inflectional slots do not express the intended grammar. It creates a named slot on an existing category and can assign existing inflectional affix MSAs to it in the same Draft.

```sh
motif compose-author-affix-slot --project language.fwdata --draft new-slot \
  --intent '{"category":"<category-id>","name":"person number","ws":"en","optional":false,"assignments":["<msa-id>"]}'
```

`category` names the existing category that owns the slot. `name` and `ws` identify its localized name, and `optional` says whether forms may omit the slot. `assignments` is an optional list of existing inflectional affix MSA ids. Each MSA's category must be the slot's category or a descendant of it. `copyAssignmentsFrom` is an optional existing slot id; the new slot also takes every inflectional affix MSA that slot holds, so a twin needs no query of its members. An MSA named in both lists is assigned once.

A slot name already used by a slot of the category or one of its ancestors is refused with `inflection.slot-name-in-scope`, naming that slot. The parser looks a template's slots up by name and keeps the first, so a second slot with the same name would be dropped from every template that lists it and do nothing.

## Obligatory twin of an optional slot

`Optional` belongs to the slot, not to a template, so one slot cannot be optional in one template and obligatory in another. Black 2.1.2.3 forces a slot with two templates: a twin slot with `optional` false and a different name, the same affixes, and a second template that lists the twin where the first lists the original. Write it as one batch:

```json
{"intents": [
  {"verb": "compose-author-affix-slot", "as": "s2",
   "intent": {"category": "<category-id>", "name": "number (required)", "ws": "en", "optional": false,
              "copyAssignmentsFrom": "<optional-slot-id>"}},
  {"verb": "compose-author-affix-template",
   "intent": {"category": "<category-id>", "name": "plural", "ws": "en",
              "prefixSlots": [], "suffixSlots": ["@s2"], "final": true}}
]}
```

The first template still lists the optional slot, so it still accepts the word without the suffix. Edit that template, or move the affixes with `compose-edit-inflectional-affix`, when the word must take only the new template.

The command stages a category-owned create, a name, an Optional value, and any requested MSA assignments. The create operation is declared as a dependency of those writes, so Draft order does not control execution. Finish the Proposal, inspect its Dry Run, then run a bounded Trial on affected words before a person Applies it.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.
