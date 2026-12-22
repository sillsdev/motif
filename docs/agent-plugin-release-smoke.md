# CLI package release smoke test

Motif ships as one CLI-only archive per platform (ADR 0045): `motif`, its MCP server, the worker, the bundled PanGloss, ICU and the agent plugin. There is no installer, window or update hook. This smoke test runs the extracted release archive, not a source build.

CI already checks the staged package folder, both marketplace manifests, the version match and the required files in `motif-plugin.zip` through `test-package-stage.ps1`, and `package-cli-smoke.ps1` checks `--version` and MCP `tools/list` on each archive. This test covers what CI cannot: the published asset, the bundled PanGloss parsing real words, and the agent clients.

Record the Motif version, OS, date, and result for every step. Use a scratch folder and a redirected profile (`HOME`, or `USERPROFILE` and `LOCALAPPDATA` on Windows) so no real project or assistant configuration is touched. Steps marked **Windows** need a Windows machine; run them with the `win-x64` archive. The other steps run on each platform you release for, and Windows covers them too.

| # | Step | Platform | Expect |
| --- | --- | --- | --- |
| 1 | Download the archive with `gh release download <tag> -p "Motif-cli-*"`. Compare its sha256 with the release's asset digest. | each | Digests match. |
| 2 | Extract it into an empty folder. | each | `motif` (`motif.exe` on Windows), `pangloss`, `SIL.Motif.Worker`, `plugin/`, `motif-plugin.zip`, `release-manifest.json`; no `SIL.Motif.App*`. |
| 3 | `motif --version` | each | The release version and its source SHA. |
| 4 | `pangloss --version`, and its sha256 against the entry in `release-manifest.json`. | each | The version in `pangloss-release.json`; hashes match. |
| 5 | Open `plugin/.claude-plugin/plugin.json` and `plugin/mcp.json`; list the skills in `plugin/skills` and in `motif-plugin.zip`. | each | Plugin name `motif` at the release version; the MCP entry is `motif mcp`; the folder and the ZIP hold the same skills, each with a `SKILL.md`. |
| 6 | `npx skills add ./plugin --list` (the standalone installer reads `skills/<name>/SKILL.md` under the plugin root, not the repository root). | each | Every skill listed. |
| 7 | Run the parse step below. | each | Five of five words analysed and accepted. |
| 8 | MCP over stdio: send `initialize` and `tools/list` to `motif mcp`. | each | `serverInfo` is motif at the release version; the default profile lists its tools, including `motif_overview`, `motif_start_proposal`, `motif_dry_run`, `motif_trial` and `motif_finalize_proposal`. |
| 9 | Client registration: `motif mcp install --client vscode --preview`, then `--client claude-desktop --config <scratch.json>` against a file that already holds another server. | each | The preview writes nothing and prints the entry. The real run adds only `motif` (command is the extracted `motif`, args `["mcp"]`) and keeps the other server. |
| 10 | `motif mcp install --client claude-code --preview`, then without `--preview` only in a throwaway profile. | each | The preview names the `claude plugin marketplace add` and `claude plugin install motif@motif --scope user` commands. The real run installs the workflow and expertise skills at user scope in a new Claude Code session. |
| 11 | Claude Desktop: upload `motif-plugin.zip` through **Customize, Plugins** after step 9, restart, and start a chat. | **Windows** (also macOS and Linux if a Desktop build is available) | The skills appear and the Motif tools are available. |
| 12 | Agent workflow: with the `motif-workflow` skill (or by hand), run `project create --autonomous --into <folder> --name <ProjectName> --vernacular <bcp47>` (the smoke acts as an agent, and this verb refuses a person's session without `--autonomous` or `MOTIF_AUTONOMOUS=1`; the tag must be valid BCP 47, for example `qaa-x-smk`), `project initialize`, `baseline capture`, then `new`, one `compose-*` change, `label`, `proposal rationale`, `proposal black --rung 1 --section <s>`, `dry-run --wait`, `trial --wait` and `finalize`. | each | A finalized Proposal with a Rationale and a Dry Run with no warnings. It stops before Apply; never run Apply. A Trial on a project with no wordforms is refused with exit 2 because it measured no words; that is expected here, and step 7 covers parsing. |
| 13 | Unsigned archive: confirm Windows reports the archive and `motif.exe` as unsigned unless SIL signing credentials were available at build time (the release notes say which). | **Windows** | Matches the release notes. |
| 14 | Windows-only runtime: steps 3, 4, 7, 8 and 12 with `motif.exe` and `pangloss.exe` on Windows paths; confirm the ICU and native DLLs load (no missing-library error on first run). | **Windows** | Same results as on Linux. |

Not covered: updating and uninstalling. The package has no update hook and no `motif mcp uninstall`; to remove a registration, delete the `motif` entry from the client's configuration by hand. Codex CLI has no `--client` value, so it has no row.

## Parse step

The parse step parses five real words against a small sample grammar with the bundled PanGloss, so the whole path runs: `motif`, the worker, `pangloss` and the grammar load. The grammar is the Tamil project `tam-v0.1.0` from [johnml1135/motif-sample-grammars](https://github.com/johnml1135/motif-sample-grammars) (CC BY-SA 4.0, about 1.4 MB; credit: the Motif tam lane and the sources listed in the release's `SOURCES.yaml`; the archive is downloaded at test time and not modified or redistributed). The repository holds no checked-in `.fwdata` fixture, so the script downloads the release and checks its sha256 against a pinned value before it extracts it.

```powershell
pwsh tools/Invoke-ReleaseSmoke.ps1 -Motif <extracted>/motif -WorkDirectory <empty scratch folder>
```

It extracts a fresh copy of the grammar, points `HOME` (and `USERPROFILE`, `LOCALAPPDATA`) at the scratch folder, and runs `motif assess <project.fwdata> --words tools/ReleaseSmoke/tam-words.txt --summary --json`, which captures a Baseline and parses the words. It fails unless `counts` shows all five words analysed and accepted, with none capped, timed out, skipped, or without an analysis. Pass `-GrammarArchive <zip>` to reuse a downloaded archive. On a Windows machine, run it with `motif.exe` for the Windows steps.

Expect a few seconds to about a quarter of a minute on a warm machine. A failure that names PanGloss (`assess.parser-killed`, `assess.out-of-memory`) or a missing `pangloss` is a release defect; a sha256 mismatch means the pinned grammar changed and the pin in `tools/MotifReleaseSmoke.psm1` needs a deliberate update. `tools/MotifReleaseSmoke.Tests.ps1` covers the checks without PanGloss.
