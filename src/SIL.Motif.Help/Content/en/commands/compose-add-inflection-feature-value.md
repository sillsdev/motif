# Add an inflection feature value

Stages one more symbolic value on an existing closed morphosyntactic feature, such as adding `Unpossessed` to a `Possession` feature.

```sh
motif compose-add-inflection-feature-value --project language.fwdata --draft unpossessed-value \
  --intent '{"feature":"<canonical ID>","name":"Unpossessed","abbreviation":"unposs","ws":"en"}'
```

`abbreviation`, `ws`, and `catalogSourceId` are optional; when `ws` is omitted, Motif uses the project's default analysis writing system, and when `catalogSourceId` is supplied it must not be blank. The feature must belong to the morphosyntactic feature system, not the phonological feature system or the exception features list. A missing or non-closed feature is refused with `inflection.unknown-feature`, and a blank name, blank or unknown writing system, blank `catalogSourceId`, or duplicate value name or abbreviation in that writing system is refused.

To create a new closed inflection feature in the first place, use [Author an inflection feature](cmd:compose-author-inflection-feature). The created value id can be referenced in [Author a feature value](cmd:compose-author-feature-value) and [Edit a stem name](cmd:compose-edit-stem-name). In one [batch](cmd:compose-batch), use `"feature": "@label"` for a feature staged earlier in the same batch and `as` to bind the new value's id for later steps.

Dry Run and Trial the Draft on affected words, revise it, then Finalize for a person to review and Apply.
