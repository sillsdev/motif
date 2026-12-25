# Edit a stem name

Rename a stem name, move it to another part of speech, add regions to it or remove regions from it. A region is one set of closed feature values; a word is eligible for a stem allomorph carrying the stem name when it matches any one region.

```sh
motif compose-edit-stem-name --project language.fwdata --draft stem-name-regions \
  --intent '{"target":"<stem-name-id>","expectedName":"PL",
    "ownerPartOfSpeech":"<part-of-speech-id>",
    "addRegions":[{"choices":[{"feature":"<number-id>","value":"<plural-id>"}]}],
    "removeRegions":[{"choices":[{"feature":"<case-id>","value":"<gen-id>"}]}],
    "name":"PLURAL","ws":"en"}'
```

`target` and `expectedName` are required, and at least one of `ownerPartOfSpeech`, `addRegions`, `removeRegions` or a rename (`name` with `ws`, given together) must follow. `expectedName` must match the stem name's name in some writing system; a stem name that changed since you read it is refused with `inflection.stem-name-changed` and nothing is staged. A region removal or owner move checks the name again when the Proposal is applied, and a rename is checked by the drift check between the Dry Run and Apply, so a name changed after the Dry Run is refused then.

`ownerPartOfSpeech` moves the stem name (keeping its id, regions and references) to another part of speech, such as a common parent category. Moving to the same part of speech, or to one that would leave an existing stem-allomorph, derivational-affix or default-stem user outside the new owner's category subtree, is refused with `inflection.stem-name-wrong-category`. The stem name's name (or new `name` when renaming in the same call) must be unique among the target category's stem names.

A region to remove is named by its exact choices, the closed feature and value ids it holds, in any order; no region id is needed. A region that does not match, or one named twice, is refused with `inflection.stem-name-region-invalid`. So is an added region equal to one the stem name keeps, and an edit that would leave the stem name with no region (add one in the same call, or delete the stem name with `compose-delete-stem-name`). Each added region follows the rules of `compose-author-stem-name`: a nonempty list of closed features, each once, each with one of its own values. A new name must be new among the category's stem names.

The Dry Run lists every stem allomorph, derivational affix and stem name that uses the stem name, because a region change reaches each of them. It does not parse words: run a Trial with a word that must keep parsing and one the removed region used to allow.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Nothing touches the live project until Apply.

## When not to use this

- A new stem name: use `compose-author-stem-name`.
- A stem name nothing uses: delete it with `compose-delete-stem-name`.
- Moving an allomorph to another stem name: use `compose-edit-stem-allomorph-stem-name`.
