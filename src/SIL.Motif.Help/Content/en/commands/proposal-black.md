# Set a Proposal's Black record

Records which rung of Andy Black's mechanism ladder a Draft or Proposal uses, with his section and each lower rung tried, or one exemption category and why the ladder does not apply. [Finalize](cmd:finalize) refuses a Proposal without it.

## Example

```text
motif proposal black my-draft --project <fwdata> --rung 3 --section 3.1 --tried "1:the suffix attaches to every verb" --tried "2:no phonological context separates the two shapes"
motif proposal black my-draft --project <fwdata> --not-applicable lexicon --reason "Adds 40 verb stems from the Bible word list"
motif proposal black my-draft --project <fwdata> --not-applicable bug-fix --corrects <appliedProposalId> --reason "The plural suffix was on the wrong slot"
```

A Mechanism record gives the rung used (1 categories and co-occurrence, 2 phonological variation, 3 inflection classes and stem names, 4 exception features, 5 separate templates or entries, 6 ad hoc rules), the section of Black's text that supports it, and every lower rung with why it failed. A rung above 1 with a lower rung missing is refused.

An exemption is one of `bug-fix`, `cleanup`, `lexicon`, `senses`, `glosses`, `guide` or `word-decision`, with a one-line reason. It is checked against the Proposal's operations, at this command and again at finalize. `lexicon`, `senses`, `glosses` and `guide` may not add or edit a rule, template, slot, allomorph or alternate, prohibition, inflection class, stem name or exception feature, and may not edit a grammar list (exception features, parts of speech). They may not change an existing stem's inflection class, features, exception features or slots either, because that is rung 3 or 4 at work; a new entry created in the same Proposal can be given a class or features and stays `lexicon`. `guide` also covers setting the active parser ([`compose-set-active-parser`](cmd:compose-set-active-parser)); no other parser setting. `word-decision` holds only what [`word-decision import`](cmd:word-decision%20import) staged. `cleanup` may only remove or merge. `bug-fix` must name, with `--corrects`, the applied Proposal it corrects; it may edit or delete existing grammar objects but not create a rule, template, slot, allomorph or alternate, inflection class, feature, exception feature, phonological rule or environment (`proposal.black-bug-fix-creates`). A refusal names the offending operation and asks for the Mechanism record.

Finalize files an issue for a Proposal that resolves none, titled with its label and carrying the same record in its rung and rungs-tried fields; `issue list` shows them. The issue is written after the Proposal is finalized; if that write fails, finalize still succeeds, says so, and names the `issue add` and `proposal link` commands that track it. A Proposal that resolves a planned issue (`proposal link --resolves`) writes a Mechanism record onto that issue instead; an exemption leaves the rung the issue already has. The record is kept with the Proposal across store upgrades. Over MCP a caller sets the record only on a Proposal it created.

## Related commands

- [Finalize a Proposal](cmd:finalize), [link a Proposal](cmd:proposal%20link) and [list the issues](cmd:issue%20list).
