# Connect an assistant

Claude is not in Motif's window. You work with Claude in Claude Desktop, through the MCP. Claude can use Motif's project tools to draft a Proposal, run a Dry Run and run a Trial. It cannot Apply. You review the Proposal in Motif and choose Apply yourself.

The one exception is Autonomous mode, which is for scripted and agent work on the command line. When `MOTIF_AUTONOMOUS=1` is set, `motif apply --proposal` is allowed only with a green Gate and a `--message`. It never accepts `--force`. See [apply --proposal](cmd:apply%20--proposal).

Motif's tools are always available to an assistant that can launch a local MCP server; there is nothing to turn on in Motif. Add `motif mcp` to Claude's MCP configuration. Upload the Motif plugin ZIP (`motif-plugin.zip`) in **Customize → Plugins**, and restart Claude Desktop. After a Motif update, upload the latest ZIP again to refresh the skills saved to your Claude account.

A new setup affects new Claude sessions. Restart Claude Desktop to apply it to a session that is already open.

In Claude Desktop, name a word, warning, Proposal or Grammar Guide section. Claude records a Request about it. Setting up Claude does not show that a live connection exists. See [Working with Claude](guide:ask-claude).
