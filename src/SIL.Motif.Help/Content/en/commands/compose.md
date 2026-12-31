# Compose steps in a Draft

Stages one or more composing steps in a Draft in one call, through the same checks as each composing command alone, and can first remove earlier operations from it. If any step is refused, or a removal is, nothing is added or removed. Nothing touches the live project until Apply.

Composing operations does not set the Draft's review text. Before Finalize, add both a short label with `motif label` and a Rationale with [`proposal rationale`](cmd:proposal%20rationale).

Each step names a composing command and carries the same closed intent that command's `--intent` takes. A step may add a `cite` object, which Motif records as operation provenance without changing the intent or its digest.

An agent (MCP, `--autonomous` or `MOTIF_AUTONOMOUS`) must cite at least one Grammar Guide section for every grammar change it stages: add `--guide <section-id>[,<section-id>...]` (MCP: the `guide` argument). Without one, or with a section that does not exist, the call is refused with `guide.cite-required` and nothing is staged. A person may cite sections too, but need not. Motif records the cited sections on each operation as review metadata; they do not change the intent or its digest. A step's `"guides": ["GDR-62"]` replaces the call's `--guide` for that step; it does not add to it. Two kinds of staging need no section because they change no grammar: `compose-author-text` writes corpus text, and the Parsimony verbs `parsimony dispose`, `revise`, `retract` and `negative confirm|retract` stage a Notebook record of a judgment on a finding, so no Guide citation is needed. A composer that writes only Sources or corpus text needs none; one you give is still recorded.

One step:

```sh
motif compose --project grammar.fwdata --draft plurals \
  --steps '[{"verb": "compose-author-phoneme", "intent": {"name": "i", "representations": ["i"]}}]'
```

Many steps in order:

```sh
motif compose --project grammar.fwdata --draft sounds --steps '[
  {"verb": "compose-author-phoneme", "intent": {"name": "i", "representations": ["i"]},
   "cite": {"source": "Grammar 2026", "locator": "§ 3"}},
  {"verb": "compose-author-phoneme", "intent": {"name": "u", "representations": ["u"]}}
]'
```

Steps run in order and each one sees the changes of the steps before it. A step may add an `as` label, and a later step may write `@label` as a whole value in its intent in place of an ID the labelled step created (a rule may use it in `placement.after` or `placement.before`). A rule step resolves `@label` only there. `@label:kind` chooses among several created objects of different kinds, and a reference that matches none or more than one is refused with the objects the step did create; `compose-batch` describes the forms. Labels match `[A-Za-z][A-Za-z0-9_-]{0,20}` and are unique within the call.

`--remove` takes operation ids, separated by commas, to take out of the Draft before the steps run, which is how a step replaces something it staged earlier:

```sh
motif compose --project grammar.fwdata --draft sounds --remove <operation id>,<operation id> \
  --steps '[{"verb": "compose-author-phoneme", "intent": {"name": "e", "representations": ["e"]}}]'
```

A removal that would leave another operation depending on it is refused; remove those operations too, or use `remove-operations` with `--force`. A refusal names the failing step's position and command.

The result lists each step's operations and the Draft's operation count afterwards. Add `--json` for the structured result.

The MCP tool is `motif_compose`, with `draft`, `steps` and `remove` arguments; it needs a profile that selects it. `compose` names its Draft with `--draft`, as the other Draft verbs do; `compose-batch` takes the same steps from a file and does not remove.
