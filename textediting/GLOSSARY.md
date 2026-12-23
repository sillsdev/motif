# SIL.TextEditing

The shared text layer for multi-writing-system text, shared by FieldWorks and Motif.

## Text

**Run**:
A stretch of text in one writing system with one set of text properties.
_Avoid_: span, segment (a segment is an interlinear unit in FieldWorks)

**Paragraph**:
A sequence of runs with its own paragraph properties and a paragraph key.

**Paragraph key**:
The host's identity for a paragraph, kept through edits by FieldWorks' split and join rules.
_Avoid_: paragraph ID, GUID

**Text property**:
A numbered formatting or data value on a run or paragraph, using FieldWorks' property numbers.

**Carried property**:
A text property carried unchanged that no part of the library interprets.
_Avoid_: opaque, unknown, lossy

**Embedded object**:
A picture, link or other object that sits inline in a run as a single placeholder character.
_Avoid_: ORC (in prose)

**Hard line break**:
A line break inside a paragraph (U+2028). It is not a paragraph separator.
_Avoid_: soft return, soft break

## Writing systems

**Writing system**:
A language written in one particular way, with its own font, direction and keyboard, as libpalaso defines it.
_Avoid_: WS (in prose), language, script

**Analysis writing system**:
A writing system used to describe and translate the language being studied.

**Vernacular writing system**:
A writing system of the language being studied.
_Avoid_: grammar (for vernacular)

**Default analysis**, **default vernacular**:
The first analysis, or the first vernacular, writing system of a project.

## Roles

**Host**:
The application that owns the data, the undo history and the styles: FieldWorks or Motif.

**Record field**:
A field of a record schema or of a FieldWorks object.
_Avoid_: property

## Blocks

**Block features**:
The set of block kinds (tables, lists, headings) a rich field of a record schema may hold. The default is all of them. When a kind is off, a Markdown import turns a block of it into plain paragraphs (ADR 0033).
_Avoid_: block settings, block flags

**Flatten**:
To turn a block that is not allowed into plain paragraphs: a table into one paragraph per row with the cells joined by a space, a bar and a space, a list item or a heading into a plain paragraph. The record reader's fix does it.
_Avoid_: strip, unformat

**Block recogniser**:
The one place that says whether a paragraph is a table row, a list item or a heading, by the host's style names (ADR 0033).

## Language service

**Language service**:
The host's explanation of what a notation's text means (an environment, a morph breakdown), behind `ITextLanguageService`: tokens, diagnostics, completions, hover and whether an insert is allowed (ADR 0030).
_Avoid_: parser, validator (the service may be neither)

**Diagnostic**:
A problem or note the language service found in a stretch of text, carried with an optional exact fix. It is a view: it is not in the document.
_Avoid_: error (a diagnostic can be a warning)

## Markdown

**FieldWorks Markdown**:
The Markdown form of FieldWorks text: a strict profile of Pandoc Markdown that people and agents read and edit, and that the clipboard carries (ADR 0028).
_Avoid_: GDR Markdown (for the general format), FWMD (in prose)

**GDR Markdown**:
A Grammar Design Record written in FieldWorks Markdown, following the GDR template.
_Avoid_: GDR profile, GDR format

**Project path**:
The path of a FieldWorks object in the designed project tree, used in links.

**Record file**:
One FieldWorks record, or part of one, as one file: YAML front matter in a strict profile holding the record's objects and fields, FieldWorks Markdown in each rich value, and for some record kinds a Markdown body (ADR 0032).
_Avoid_: entry file, YAML export

**Record schema**:
The data that says which record kinds, object types and fields a record file may have and what kind of value each field holds, so the reader types every value by its path and not by YAML's rules (ADR 0032).
_Avoid_: model (that is liblcm's), JSON Schema (that is what the record schema publishes for editors)

**Body field**:
The one rich field of a record kind written as the Markdown body below the front matter, such as a notebook record's description. A lexical entry has none.
_Avoid_: main field, content

## Repository

**Sealed folder**:
SIL.TextEditing as one folder inside a host repository (first `textediting/` in Motif), with its own build, solution,
tests and documents. The host references into it; it references nothing outside itself except the host's shared-settings
file and `SilVersions.props` (ADR 0034).
_Avoid_: subtree, submodule, vendored copy

**Pull out**:
Copy the sealed folder into another repository (its own again, or FieldWorks) and make it build there (ADR 0034).
_Avoid_: migrate back, extract
