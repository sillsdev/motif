# Reading why a word fails

[`explain`](cmd:explain) records the parser's search for one word:

```powershell
motif explain --word <word> --project <fwdata>
```

Start with the result and search status:

- A completed search can find an analysis.
- A completed search can finish without finding one.
- An unfinished search records why it stopped. It is not evidence that no analysis exists, even when the trace contains none.
- A word with a character the grammar's character table does not define has nothing to parse.

Then read where each path stopped, with its input, output, raw reason code and the operands captured at a rejection. A rule that was **Tried** was not necessarily **Applied**. **Blocked** names the recorded event without identifying an unrecorded blocker or treating it as the whole word's failure.

A reason or rejection detail that was not recorded is missing evidence. A raw reason code is separate from the actual features or environment the parser captured. Do not infer a responsible rule from a nearby rejection or assume that every failed path explains the word's result. One attempt may fail while another succeeds.

A grammar source that was not recorded means the trace's source save cannot be established. Missing FieldWorks word context does not mean FieldWorks has no analysis. `--out` writes the whole answer, and `explain --load` reads a saved trace.
