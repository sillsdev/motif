# Review a Proposal

Read the Proposal with [`show`](cmd:show), including its Rationale and Comments. `--current` puts the value the project holds now beside each proposed one.

Then measure it:

1. [`trial`](cmd:trial) parses with the Proposal on a throwaway copy of the project.
2. [`proposal trial`](cmd:proposal%20trial) reads the Trial report, and [`query readings`](cmd:query%20subject) compares Readings.
3. [`dry-run`](cmd:dry-run) records what would change in FieldWorks.

Evidence names its Text and its limits. Missing detail is unavailable, and an incomplete listing does not establish a total of zero.

Add a Comment with [`proposal comment add`](cmd:proposal%20comment%20add). A Comment uses FieldWorks Markdown. Once the Proposal is decided, Comments freeze.

To set a Proposal aside, use [`defer`](cmd:defer); [`undefer`](cmd:undefer) brings it back. To decline it, use [`reject`](cmd:reject%20--proposal). To write it to FieldWorks, see [Apply to FieldWorks](guide:apply-to-fieldworks).
