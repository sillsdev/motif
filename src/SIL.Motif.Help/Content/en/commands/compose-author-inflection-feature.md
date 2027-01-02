# Author an inflection feature

Add a closed morphosyntactic feature and the values it can take, such as Number with Singular and Plural. One call stages the feature and all its named values in the project's morphosyntactic feature system.

```sh
motif compose-author-inflection-feature --project language.fwdata --draft number \
  --intent '{"name":"Number","ws":"en","abbreviation":"num","values":[{"name":"Singular","abbreviation":"sg"},{"name":"Plural","abbreviation":"pl"}]}'
```

`values` must contain at least one object with a `name`, an optional `abbreviation`, and an optional `catalogSourceId`. Value names must be distinct after Unicode normalization, and the feature name must be new in that writing system. The writing system must be known to the project. An optional top-level `catalogSourceId` records the catalog source identifier on the feature itself; when supplied, a `catalogSourceId` must not be blank.

The result names every created entity. The `createFeatures` operation supplies the feature id; each `createValues` operation supplies a value id. Use [Add an inflection feature value](cmd:compose-add-inflection-feature-value) to add another choice to a closed inflection feature that already exists. Existing feature-structure and feature-value composers attach these choices to a stem's grammatical info. Use `categories` only when FieldWorks should offer the feature on a part of speech; otherwise leave it out and only the parser sees the feature. It lists existing part-of-speech ids, and one that is not in the project is refused with `inflection.unknown-category` naming it. This command makes no entry assignments.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to record the source on every operation this command produces.

Dry Run and Trial the Draft on affected words, revise it, then Finalize for a person to review and Apply.
