# Grounding a refusal or warning

A refusal or warning that says "FieldWorks does X" or "the engine does X" is a claim about someone else's
behaviour. The rule is [ADR 0037](../../../../docs/adr/0037-fieldworks-already-has-the-answer.md) D5. The PR shows
all three before it lands:

1. **Intent from a definition:** the LibLCM data model text, Black's HermitCrab documentation, the FLEx UI or the
   grammar sketch, or an open LT- ticket. Engine code is not a definition.
2. **Behaviour from a run:** an fpc fixture run on the C# reference. When the run and a code reading disagree, the
   run wins. A logged warning is not a dropped item: quote the control flow (continue, return or skip), not a line range.
3. **The conformance lead's verdict:** intended, a Machine defect, or a FieldWorks defect. Refuse only on "intended".

The mechanical check: the entry in `src/SIL.Motif.Help/Content/en/refusals.json` carries

```json
"grounding": {"fpc": "edge-cases/<case>", "definition": "<source of the intent>", "verdict": "intended"}
```

or `"pending": "owner/repo#number"` in place of `fpc` while the fixture's pull request is open.
`RefusalGroundingTests` fails when the case is not in `evals/fpc-cases.lock.json`, and when a `why` names HermitCrab
without a `grounding`. Raise the pin with `evals/Update-FpcCases.ps1 -Checkout <fpc clone>`; it reads local git
objects and fetches nothing. A warning has no registry entry; its PR cites the same three things.
