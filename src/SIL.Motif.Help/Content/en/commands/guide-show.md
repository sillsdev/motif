# Read a Grammar Guide section

`guide show --project <fwdata> <section-id> [--limit <n>] [--cursor <cursor>] [--out <file> [--force]]` reads one section of the Grammar Guide from the current Baseline. It is a read and needs no mode. The section can also be named by its canonical id.

The default text view shows the record and its Discussion. `--json` returns the record's rich text runs, styles and writing systems. `--format fw-md` instead prints the whole record as FieldWorks Markdown: title and abstract alternatives, then Discussion. Choose either `--json` or `--format fw-md`.

`--as-of <draft-or-proposal>` reads the Baseline and lays that Draft's or Proposal's edits of this section over it, so you see the section as it would read once applied. It stages and changes nothing; an unknown name is refused (`draft.not-found`). With `--format fw-md` it prints the previewed record, ready to edit again.

```text
motif guide show --project Koro.fwdata GDR-1 --format fw-md
```

The Markdown starts with `fwmd: 1`, the record path, GUID, parent and position, followed by one fenced div per record field and writing system. The default analysis alternative has no `ws` attribute. Reading changes no project text and stages no changes. A missing Baseline or unknown record is refused, as for the default view.

## Paging

The text and `--json` views hold as many Discussion paragraphs as fit the 8 KB read budget, at least one, with the title, abstract, styles and writing systems on every page. `total` says how many paragraphs the Discussion holds and, when more remain, `nextCursor` and `nextStep` say how to read them; follow `nextCursor` until it is absent. `--limit <1-200>` sets the page size exactly and `--cursor <nextCursor>` picks the page (MCP `limit` and `cursor`). `--out <file>` writes every paragraph to that file as JSON (`--force` replaces one) and adds an `out` receipt with `path`, `format`, `rows` and `sha256`. A cursor this command did not return, or a limit outside that range, is refused with `paging.invalid`. `--format fw-md` is the whole record, the input `guide edit` takes, and is never paged: it refuses `--limit` and `--cursor`. It prints when it fits the read budget; over it the command refuses (`guide.show-over-budget`, with `bytes` and `budgetBytes`) and names the round trip: `guide show <section-id> --format fw-md --out <file>` writes the whole document (`--force` replaces a file), then edit the file and stage it with `guide edit <section-id> --from-file <file>`. Over MCP, `format` fw-md takes `out` and `force` the same way and `motif_guide_edit` takes the text.

Markdown output uses UTF-8 without a byte-order mark and LF line endings.

The generated `motif_guide_show` MCP tool takes `id` and `project`, with optional `format` and `asOf` (a Draft name or Proposal id to preview): `json` (the default) returns the rich text response, and `fw-md` returns the whole document as a string in `result`. It reads the Baseline and stages no changes. With `id` left out the same tool is `guide list`: it returns every section with its section number (`format` and `asOf` then refuse). `guide check` is the `motif_guide_check` tool and `guide decide` is `motif_guide_decide`.

An MCP caller may write `--out` only inside the worker root (`MOTIF_WORKER_ROOT`) or the `motif-out` folder of the system temp folder, after symlinks are followed; any other path is refused with `read.out-outside-allowed-roots`, which names those folders. A command-line agent (`--autonomous`) or person may write wherever the operating system permits; a refused write returns `read.out-unwritable`. For every agent (MCP or `--autonomous`), an existing file is kept unless `--force` is given, and `--force` replaces only a file Motif wrote that is unchanged since (`read.out-not-motif-file` otherwise); `.motif-out-receipts.json` is Motif's own ledger and no `--out` may name it (`read.out-reserved-name`), and no call replaces a directory (`read.out-is-directory`).
