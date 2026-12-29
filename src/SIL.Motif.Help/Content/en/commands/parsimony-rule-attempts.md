# Check a batch for same-shape additions

`parsimony --rule-attempts --plan <intents.json>` reads the intents file you would give `compose-batch` and groups the variants it adds by shape. A shape is the variant type, the environments and the spelling change from the main form, such as a lost final vowel. Five or more variants of one shape may be one rule, so the check reports the group.

## Example

```powershell
motif parsimony --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --rule-attempts --plan ".\variants.json" --json
```

The answer lists each group of five or more with its shape and size. It reads the intents and the main entries' forms from the current Baseline. It runs no parse and changes nothing.

The check is a hint. It holds nothing, and `[parsimony] block-on` does not accept `P-variant-same-shape`.

The same groups appear in the Trial review summary.

## Related commands

- [Review grammar parsimony](cmd:parsimony) queues a single measure without waiting.
- [Run every Parsimony measure](cmd:parsimony%20--measure%20all%20--wait) includes the variant-shape count.
