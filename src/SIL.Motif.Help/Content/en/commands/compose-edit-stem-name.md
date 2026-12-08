# Edit a stem name

Rename a stem name, add regions to it or remove regions from it. A region is one set of closed feature values; a word is eligible for a stem allomorph carrying the stem name when it matches any one region.

```sh
motif compose-edit-stem-name --project language.fwdata --draft stem-name-regions \
  --intent '{"target":"<stem-name-id>","expectedName":"PL",
    "addRegions":[{"choices":[{"feature":"<number-id>","value":"<plural-id>"}]}],
    "removeRegions":[{"choices":[{"feature":"<case-id>","value":"<gen-id>"}]}],
    "name":"PLURAL","ws":"en"}'
```

`target` and `expectedName` are required, and at least one of `addRegions`, `removeRegions` or a rename (`name` with `ws`, given together) must follow. `expectedName` must match the stem name's name in some writing system; a stem name that changed since you read it is refused with `inflection.stem-name-changed` and nothing is staged. A region removal checks the name again when the Proposal is applied, and a rename is checked by the drift check between the Dry Run and Apply, so a name changed after the Dry Run is refused then.

A region to remove is named by its exact choices, the closed feature and value ids it holds, in any order; no region id is needed. A region that does not match, or one named twice, is refused with `inflection.stem-name-region-invalid`. So is an added region equal to one the stem name keeps, and an edit that would leave the stem name with no region (add one in the same call, or delete the stem name with `compose-delete-stem-name`). Each added region follows the rules of `compose-author-stem-name`: a nonempty list of closed features, each once, each with one of its own values. A new name must be new among the category's stem names.

The Dry Run lists every stem allomorph, derivational affix and stem name that uses the stem name, because a region change reaches each of them. It does not parse words: run a Trial with a word that must keep parsing and one the removed region used to allow.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Only a person can Apply the Proposal.

## When not to use this

- A new stem name: use `compose-author-stem-name`.
- A stem name nothing uses: delete it with `compose-delete-stem-name`.
- Moving an allomorph to another stem name: use `compose-edit-stem-allomorph-stem-name`.
