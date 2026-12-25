# Author a wordform

Stores one wordform by its form and writing system, so a spelling or analysis can be recorded for a corpus word the project does not yet hold.

```sh
motif compose-author-wordform --project language.fwdata --draft <name> \
  --intent '{"form":"<word>","writingSystem":"<tag>"}'
```

`form` and `writingSystem` (a vernacular writing system of the project; an analysis one is refused, naming the vernacular ones) are required and the intent is closed. `form` is one NFD word without spaces; text that is not NFD is refused, as in `compose-author-text`.

FieldWorks finds a wordform by its exact form in a writing system and creates it only when none exists. This command does the same. When the project, or an earlier operation in the Draft, already holds the wordform, nothing is staged and the operation count is unchanged. Otherwise one creation is staged.

The wordform's identity, and the creation's operation id, are derived from the writing system and form alone. Composing the same intent on a scratch copy and on the project therefore gives the same operation, with the same id and payload. The misspelled decision it is usually paired with derives its operation id from the wordform and the decision's evidence, so a whole Draft of both composes to the same intent digest on a scratch copy and on the project. Other operations in the Draft refer to the wordform by form, not by a minted id: write `"wordform": "lookup:wordform:<word>|<tag>"` in `compose-edit-analysis-decision`. It resolves after the creation, whether the creation was staged by an earlier command or earlier in the same `compose-batch`, and the later operation depends on it.

Two open Drafts that both author the same new wordform clash at Apply: the second is refused because the wordform then exists.

Different spelling or case is a different wordform. It works inside `compose-batch`. Nothing touches the live project until Apply.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite the operation.
