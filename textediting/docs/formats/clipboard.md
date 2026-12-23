# Clipboard

A copy puts several **clipboard forms** on the clipboard at once, and a paste reads the best one it holds (ADR 0029). The host registers
the forms in `ClipboardForms` and reads and writes the clipboard itself. `SIL.TextEditing` depends on neither liblcm nor the Markdown
library.

## The forms

| Form | Id | Clipboard format name | Payload | Provided by | Default paste order | "Copy as" | Status |
|---|---|---|---|---|---|---|---|
| FieldWorks TsString | `TsString` (`ClipboardForms.TsStringId`) | `TsString` | a host object: FieldWorks' .NET-serialised `TsStringWrapper` | the FieldWorks host | 1st | no | The id ships. The host writes the form. |
| FieldWorks Markdown | `FieldWorks Markdown` (`ClipboardForms.FieldWorksMarkdownId`) | `SIL.TextEditing.FieldWorksMarkdown` | text: [FieldWorks Markdown](fieldworks-markdown.md) with its front matter | `FieldWorksMarkdownClipboardForm` in `SIL.TextEditing.Markdown`, registered by the host | 2nd | yes | Shipped. |
| Plain text | `text/plain` (`ClipboardForms.PlainTextId`) | the system's text format | text: the paragraphs' text joined with `\n`, in NFC | the host | 3rd | always | Shipped. |
| Runs dump | `SIL.TextEditing.Runs.v1` | `SIL.TextEditing.Runs.v1` (`Interchange.ClipboardFormat`) | text: `Interchange` XML | `InterchangeClipboardForm` in `SIL.TextEditing` | not in it | yes | Shipped, for tests and debugging only. |

### FieldWorks TsString

FieldWorks puts a .NET-serialised `TsStringWrapper` on the clipboard under `TsString`. That class lives in FieldWorks' own SimpleRootSite
assembly. This library neither references nor copies it, and nothing here writes under `TsString`. A FieldWorks host registers its own
form with the id and format name `TsString`:

- its `Write` builds the wrapper from the fragment's paragraphs, and its `Read` unwraps it.

A TsString copy of several paragraphs joins them with `"; "`. Under the default paste order TsString is read first, so such a copy,
pasted elsewhere, arrives as one paragraph, as in FieldWorks. To keep the paragraph breaks, a host registers a FieldWorks Markdown
form and puts its id before `TsString` in `PasteOrder`.

### FieldWorks Markdown

The host registers `FieldWorksMarkdownClipboardForm` from `SIL.TextEditing.Markdown`. Its id is
`ClipboardForms.FieldWorksMarkdownId`, its format name is `FieldWorksMarkdownClipboardForm.ClipboardFormatName`
(`SIL.TextEditing.FieldWorksMarkdown`), and its payload kind is `Text`.

```csharp
var markdown = new FieldWorksMarkdownClipboardForm(projectMarkdownOptions);
markdown.OnRead = result => ShowFindings(result.Diagnostics);
forms.Add(markdown);
```

The payload is a whole FieldWorks Markdown text **with its front matter**, so unmarked text never takes its writing system from the
target project's defaults. Each operation uses the host's `MarkdownOptions` with `WriteFrontMatter = true` and `NormalizeText = false`,
without changing those options. Copy and read preserve stored run text, including NFC and NFD.
Paragraph keys do not travel. The form has no LCModel dependency.
The host supplies object and path resolvers through the options too. For interactive rebinding of an unknown GUID by its path,
set `UnknownGuids = UnknownGuidPolicy.RebindByPath` and supply `Paths`; the form honors the host's link policy.

`OnRead` receives the complete `MarkdownParseResult` for every text payload parsed, including rejected payloads. Supply a writing-system
mapper and a style catalog through the options to check names against the target project. Unknown ids and style names produce the
existing `fwmd.ws.unknown` and `fwmd.style.unknown` findings and remain in the recovered paragraphs; they do not throw or reject the form.
Unknown styles remain named for the host to resolve.

Missing or incomplete front matter, an unsupported `fwmd` version, and record files are declined so paste can try the next form.
Other parser findings accompany the recovered fragment. Non-string payloads are declined; bytes are never guessed as text.

FieldWorks Markdown is a back end first (agents, files, drafting). On the clipboard it is an extra form. Registering it does not change
the default TsString-first paste order. A host that wants Markdown's paragraph breaks ahead of TsString puts its id first explicitly.

### Runs dump (tests and debugging)

`Interchange.ToXml` writes every run, writing system and property, with nothing lost. ADR 0029 retired it from the user's clipboard;
`InterchangeClipboardForm` exists so that tests can carry formatting without liblcm or the Markdown library. Its
shape, from `src/SIL.TextEditing/Interchange.cs`:

| Element | Attributes |
|---|---|
| `Runs` | the root |
| `Para` | `style`, `rtl` (`1` or `0`), `defws`, then one attribute per property: `i_<number>="<variation>:<value>"` for an integer property, `s_<number>="<text>"` for a string property |
| `Run` | `ws`, `objdata` when the run has object data, and the property attributes; the text is the content |

A backslash, a control character, a lone surrogate and U+FFFC are escaped as `\\` and `\uXXXX` in text and string values, so any XML
reader gets the exact UTF-16 back. `Interchange.Json` is a JSON dump of a document for exact comparison in tests; it is not a clipboard
form.

## Planned: Word HTML and RTF

> **Planned. Nothing in this section is built.** It says what the owner has decided, so that integrators know what is coming.

The owner decided on 2026-11-05 (recorded as planned additions in ADR 0031):

- Copy writes Word-compatible HTML and RTF. This reverses ADR 0029's "no HTML or RTF". TsString stays first on paste between FieldWorks
  fields.
- Paste reads HTML only. Whether to read RTF is decided after testing with Word.
- Paste from Word keeps meaning (emphasis, links, styles, language, writing system) and drops fonts, sizes and colours. A host setting
  allows full formatting.
- Writing systems travel as character styles named `<Style>[lang=<ws>]`, as FieldWorks' Word export does. A host switch turns this off.
- Host callbacks for footnotes and pictures are defined in the first version's API and built right after it.
- The paste order becomes TsString, FieldWorks Markdown, HTML, RTF, plain text.
- There is no "Copy as HTML source".
- HTML is read with the AngleSharp package, if it passes the AOT check.
- One new project, `SIL.TextEditing.WordInterchange`, holds the importer and the exporter.

Not decided yet: the forms' ids and format names. The Windows clipboard names are `HTML Format` and `Rich Text Format`. Both forms
would carry bytes, so neither could be used with "Copy as". `IClipboardForm` needs no change.

## Planned: tables on the clipboard

> **Planned.** See [Tables](tables.md) for the storage and editing design.

- On the Markdown side a table stays a standard pipe table.
- Tab-separated text pasted at a paragraph boundary becomes a table, and "Paste as table" is offered too.
