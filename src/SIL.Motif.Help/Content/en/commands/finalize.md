# Finalize a Proposal

Finalizes a Draft as an immutable Proposal revision for a person to review. Evidence for unchanged content on the same Baseline remains current.

The Draft must have both a short label and a Rationale before it can be finalized. If either is missing, set the label with `motif label` or the Rationale with [`proposal rationale`](cmd:proposal%20rationale), then retry Finalize. Finalize also refuses a Rationale with findings, and lists them with their lines and columns. When the Rationale links to the project and the Baseline cannot be read to check it, Finalize refuses until it can.

The Proposal also needs a Black record, set with [`proposal black`](cmd:proposal%20black): the rung of the mechanism ladder it uses, or one exemption category with a reason. Finalize refuses (`proposal.black-record-missing`) without it, and refuses a stated exemption that an operation breaks (`proposal.black-exemption-violated`). A Proposal that resolves no Backlog item gets one filed at finalize, linked with `resolves`, carrying the record as its rung and rungs tried.

Finalize also refuses (`source.path-missing`) a Draft that would leave an Active corpus, word-list or non-word Source without a path: give the Source a path with [Set or clear a Source's path](cmd:compose-set-source-path), or set it Removed with [Remove or restore a Source](cmd:compose-set-source-status).
