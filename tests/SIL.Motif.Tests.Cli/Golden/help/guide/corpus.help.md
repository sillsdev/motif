# Corpus

A **Corpus** is a body of text that Motif searches for evidence. It keeps each Document in order, with repeats, and records where the text came from and what its licence allows.

A Corpus is not the same as your FieldWorks **Texts**. A Text is an interlinearized document in your FieldWorks project. You read it in **Texts** and approve analyses there. A Corpus lives outside the FieldWorks project, in Motif's own files. Motif reads it and does not write to the FieldWorks project. The text in a Corpus does not have to be in your project at all.

## What goes in a Corpus

A Corpus holds Documents. A **Document** is one source unit, such as an article, a story or a file. Motif records each Document's source, title and a content hash, so a measurement can say which version of the text it used. Motif records the Corpus's origin, licence, tokenizer and what derived uses the licence allows. An unknown permission stays unknown. It does not count as permission.

## Look at a Corpus in the window

Choose **Tools → Corpus** to open the Corpus viewer. It opens in its own window and is read-only. It lists the **Corpora**, the **Documents** of the one you select, the **Wordforms** of the Document and the **Source Contexts** of the Wordform you select. The right side shows the Document's source text. The window carries an "Interim Boundaries" notice, because the word boundaries it shows are not final.

## Work with a Corpus on the command line

- [Add a Source](cmd:source%20add) with `--kind corpus` registers a Corpus with its origin, licence, provenance and filter.
- [Add a Corpus Document](cmd:add-document) reads one file or web page and stores it as a Document.
- [Load a Corpus bundle](cmd:add-corpus-bundle) records a Corpus and its Documents from a bundle that a fetching tool wrote.
- [List Sources](cmd:source%20list) and [Show one Source](cmd:source%20show) read what is recorded.

## Ask what a Corpus shows about your grammar

You can also search a plain word list or a folder of text files without registering a Source first, by giving `--corpus <path>`; `--corpus source:<id>` reads one registered Source, and with no `--corpus` a verb reads every corpus and word-list Source. [Query a corpus](guide:query-a-corpus) shows how. You can put the same queries in the Grammar Guide, where they run when you read the section. See [Query blocks in the Grammar Guide](guide:guide-query-blocks).
