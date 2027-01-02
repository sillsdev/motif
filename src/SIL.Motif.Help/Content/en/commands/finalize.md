# Finalize a Proposal

Finalizes a Draft as an immutable Proposal revision for a person to review. Evidence for unchanged content on the same Baseline remains current.

The Draft must have both a short label and a Rationale before it can be finalized. If either is missing, set the label with `motif label` or the Rationale with [`proposal rationale`](cmd:proposal%20rationale), then retry Finalize. Finalize also refuses a Rationale with findings, and lists them with their lines and columns. When the Rationale links to the project and the Baseline cannot be read to check it, Finalize refuses until it can.

The Proposal also needs a Black record, set with [`proposal black`](cmd:proposal%20black): the rung of the mechanism ladder it uses, or one exemption category with a reason. Finalize refuses (`proposal.black-record-missing`) without it, and refuses a stated exemption that an operation breaks (`proposal.black-exemption-violated`).

Finalize also refuses (`source.path-missing`) a Draft that would leave an Active corpus, word-list or non-word Source without a path: give the Source a path with [Set or clear a Source's path](cmd:compose-set-source-path), or set it Removed with [Remove or restore a Source](cmd:compose-set-source-status).

## Warnings

A Draft that creates entries citing a licensed source (a citation source of the form `<source>@<revision> <licence>`, excluding CC0 and public-domain licences) and writes no Attribution tag for that source into their Bibliography finalizes, with a warning that counts them. The Dry Run carries the same warning. Add the tags with [`compose-set-entry-attribution`](cmd:compose-set-entry-attribution).

A new entry whose lexeme or citation form is in a `negative` review word set of `.motif.toml` is also named, with the set's id. Finalize does not refuse it, since it may be a real name and the list wrong: change the Draft, or correct the list.

## The issue it writes

Finalize also tracks the Proposal in the project's [issues](cmd:issue%20list), which writes and saves the project file. A Proposal that resolves no issue gets one filed, marked `filedBy: finalize`, linked with `resolves`, carrying the record as its rung and rungs tried; its text is public if the project file is published. A Proposal that already resolves an issue gets no second one: a Mechanism record is written onto it, and nothing is saved when the issue already says the same. The person's own pending changes are not tracked.

The Proposal is finalized first and stays finalized whatever happens to the issue. When the issue cannot be written (FieldWorks has the project open, another writer holds it, the project is not initialized, or the save fails), the result carries `trackingProblem` with the commands that repair it.
