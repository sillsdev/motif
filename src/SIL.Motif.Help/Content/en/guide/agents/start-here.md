# Using Motif from an agent

## Who is calling

A CLI call counts as a person; agents are told apart by MCP. Claude Code uses Motif through MCP and asks the person before it uses the CLI, unless the developer has said "act on my behalf". The CLI is the person's tool.

A lane that passes `--autonomous` or sets `MOTIF_AUTONOMOUS=1` opts in to agent rules: it cannot approve, and the verbs only a person may run are refused. `MOTIF_AGENT` and `MOTIF_LANE` grant or withhold no permission.

The rest of this page shows the CLI, for a person and for an agent that has been given leave to use it.

## Writing issues

Every issue write loads and saves the whole project, which takes a while on a large one. When you have several changes, such as a plan of new issues with their links, make them with one [`issue batch`](cmd:issue%20batch) (`motif_issue_batch` over MCP) and not one command each.

## Calling Motif

Call Motif as `motif <verb> ...`. Each process handles one command; durable project state is stored between calls, so commands do not depend on a setup command in the same process. Use an explicit project path with commands that accept `--project` or take the `.fwdata` path as a positional argument.

Prefer `--json` when the command’s usage line supports it, and read the response from stdout. Do not parse the human text rendering. For example:

```powershell
motif overview --project "C:\Projects\Sena.fwdata" --json
motif assess "C:\Projects\Sena.fwdata" --all-wordforms --json
motif jobs list --json
```

To list help entries in one call, run `motif help --all --json`. The JSON has a `locale`, a `siteRoot`, and `entries` for available CLI commands, glossary terms and Guide pages. Each entry has a kind, code, slug, title, description, a `helpPage` field containing the full Help page Markdown when a page exists, and a URL; command entries also include usage lines and a surface. For one entry, `motif help <code>` prints its title, description, URL, and (for a command) usage. Add `--full` to print the expanded page, or `--json` to get that entry's metadata, including its full Help page when available. The documentation website also publishes `llms.txt`, a plain-text index of every page. With no arguments, `motif` prints the usage catalog to stderr and exits with code 1.

[Connect an assistant](guide:ai-assistants) explains the client steps. The MCP server starts with `motif mcp`; each project tool takes a Known project name or recorded path in its `project` argument. Use the workflow resource to draft, Dry Run, Trial, revise and Finalize a Proposal. A person reviews it and chooses Apply. No MCP tool can Apply. A lane that opted in with `MOTIF_AUTONOMOUS=1` can run `motif apply --proposal`, but only with a green Gate and `--message`. `--force` is refused. See [apply --proposal](cmd:apply%20--proposal). Most commands run synchronously, but `baseline capture`, `dry-run`, and `trial` enqueue jobs. See [Working with jobs](guide:agents/work-with-jobs). For errors and retries, see [Output and exit codes](guide:agents/output-and-exit-codes).

Before composing rules, read the encoding guide for the phenomenon: `motif help` lists the guides, and `motif help guide:encoding/workflow --full` shows the working order. Over MCP the same text is the `motif_guide` tool. To check one word, use `motif_explain`; to find a composer for a goal, use `motif_find_composer`.

A completed Trial has a saved report. Read its summary and limitations with `proposal trial`, and write the whole report to a file with `--out` when you need every word. In MCP, `motif_trial` runs a Trial and `motif_proposal_trial` reads, checks and refreshes its report. No red flags means the result is not bad. It does not mean the result is good.
