# Edit affix class restrictions

Replace the exact inflection class restriction set on an existing inflectional affix form, an ordinary affix or an affix process such as an inflectional reduplication.

```sh
motif compose-edit-affix-inflection-classes --project language.fwdata --draft numerals \
  --intent '{"target":"<affix-form-id>","expectedInflectionClasses":[],"inflectionClasses":["<class-id>"]}'
```

All three intent fields are required. Both class lists are unordered sets of canonical ids; `expectedInflectionClasses` must match the form's current memberships. An empty `inflectionClasses` list removes every restriction, leaving the form unrestricted rather than prohibiting attachment.

The target must be a usable ordinary inflectional prefix, suffix or interfix form with a vernacular spelling, or an affix process of any affix morph type, which the parser also restricts by these classes. A spelling that writes a bracket pattern is not refused. Circumfix entries are refused. The entry must have at least one inflectional grammatical-info record, and each record must have a usable category. Class ids returned by earlier composition calls in the same Draft can be used directly, and their dependencies are declared from the references.

This editor applies to inflectional affixes. The parser ignores a derivational affix's form classes; use `compose-edit-derivational-affix-restriction` to set its From Inflection Class and From Exception Features.

Use this editor through the CLI; it is not exposed as an MCP tool.

Add `--cite-source <text>` and optionally `--cite-locator <text>` (at most 300 characters) to cite every operation this command produces. Review the Dry Run effects and run a Trial on affected words before Finalize; nothing touches the live project until Apply.
