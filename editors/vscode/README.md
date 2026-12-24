# Cameo for Visual Studio Code

Syntax highlighting (`source.cameo`) and save-time static diagnostics for `.cameo` files powered by the `cameo` CLI (`cameo check --json`).

## Settings

- `cameo.path`: Path to the `cameo` executable (default: `"cameo"`).
- `cameo.checkOnSave`: Run `cameo check --json` when opening or saving `.cameo` files in trusted workspaces (default: `true`).

## Verification

```bash
node editors/vscode/test.js path/to/cameo
```

## Templates

Interpolated single-line and triple-quoted strings highlight embedded
expressions and numeric suffixes such as `.3f`, `.2%`, `,`, `.2eng` and
`.2si`. Doubled braces are escapes. Triple-quoted content keeps literal
backslashes. The tag of a [tagged template](../../docs/language.md#tagged-templates)
such as `typst$"..."` is colored as a function. Save-time validation comes from the configured CLI. Use a
matching build to check spread, `snapshot` and `dedent`. See the
[language guide](../../docs/language.md#formatting-engineering-values).

## Cameo-config templates

Open `capture.cameot` or `capture.config.json` beside `capture.schema.json`. With the Cameo language
server enabled, edits are checked against the saved schema. Template completion lists
root fields and Go to Definition jumps to the property's line. Reopen or edit
the template after changing a schema or partial. Without a matching schema
the extension still highlights output expressions and control tags.

In a .cameot file, use the template, for, if, include and si snippet prefixes.
The template snippet selects Cameo mode explicitly so doubled braces print
literally. Check the saved file with `cameo template check FILE SCHEMA`.

Native templates also offer let, block and param snippets. Use completion
after a loop variable and dot for simple schema-backed collections. Go to
Definition on a local navigates to its binding. The file workflow recognizes
unsaved expressions and saved sibling partial or layout files. See
[Cameo Templates](../../docs/templates.md).

## Preview a template

Open a saved .cameot file in a trusted workspace and run **Cameo: Preview
Template**. Choose the locale. The CLI uses sibling .schema.json and
.config.json files and displays plain text beside the template.
Use name.csharp.cameot with name.schema.json for portable C# diagnostics
on edits. The preview runs on the VM and does not execute generated code.

Use name.browser.cameot with name.schema.json for JavaScript target
diagnostics. Use the browser example to inspect the emitted view.

The preview picker supports invariant, en-US, de-DE, fr-FR, es-ES,
it-IT, pl-PL, ru-RU, ja-JP and ar-EG. Use native preview for named
integer categories such as `{else few}`.
