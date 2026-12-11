# Connect an assistant

Claude is not in Motif's window. You work with Claude in Claude Desktop, through the MCP only: Motif gives Claude Desktop no command-line or shell access. For Claude Code and the command line, see [Using Motif from an agent](guide:agents/start-here). Claude can use Motif's project tools to draft a Proposal, run a Dry Run and run a Trial. It cannot Apply. You review the Proposal in Motif and choose Apply yourself.

Motif's tools are always available to an assistant that can launch a local MCP server; there is nothing to turn on in Motif. Run `motif mcp install --client claude-desktop` (add `--preview` to see the change first), or add `motif mcp` to Claude's MCP configuration yourself. `--client vscode` and `--client claude-code` set up VS Code and Claude Code the same way. Upload the Motif plugin ZIP (`motif-plugin.zip`) in **Customize → Plugins**, and restart Claude Desktop. After a Motif update, upload the latest ZIP again to refresh the skills saved to your Claude account.

A new setup affects new Claude sessions. Restart Claude Desktop to apply it to a session that is already open.

In Claude Desktop, name a word, warning, Proposal or Grammar Guide section. Claude records a Request about it. Setting up Claude does not show that a live connection exists. See [Working with Claude](guide:ask-claude).
