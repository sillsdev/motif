# Sources

A Source names material outside your FieldWorks Texts: a Paratext project, a folder of documents, a word list or a list of non-words. A Source's **Context** is the books and chapters the project works on.

- [`source list`](cmd:source%20list) and [`source show`](cmd:source%20show) read what is recorded.
- [`source add`](cmd:source%20add) stages a new Source in the pending changes. With `--folder` it records a Paratext folder on this machine at once; the folder stays local.
- [`source passage`](cmd:source%20passage) and [`source where`](cmd:source%20where) read a Source's text and places.

Staging a Source does not change the FieldWorks project until you apply it. Paratext text is never imported into the FieldWorks project. No missing count is shown as zero, and reading Sources does not start a parse.
