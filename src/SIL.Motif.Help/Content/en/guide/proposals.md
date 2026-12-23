# Proposals

A [Proposal](term:proposal) is a set of changes a person or an assistant has proposed. [`proposals`](cmd:proposals) lists them, grouped by what to do next, with the numbers each one's latest Trial measured. A Proposal shows who built it, the model and the question only when an MCP session recorded them.

[`show`](cmd:show) reads one Proposal with its status, Rationale, Comments and changes. [`proposal review`](cmd:proposal%20review) lists the changes in the order to read them. Closed Proposals are listed with `--include-set-aside`.

Read [Review a Proposal](guide:review-a-proposal) and [Apply to FieldWorks](guide:apply-to-fieldworks) before applying.

To bring in changes you made in an edited record file, run [`import`](cmd:import). Without `--draft` it only reports what the file would change and what it cannot; with `--draft <name>` it stages a Draft. Nothing is applied until a person applies it.
