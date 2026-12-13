# Template engine survey and delivery priorities

Reviewed 2026-12-12. The comparison covers 42 engines, template libraries
and generation tools across multiple ecosystems. It is a representative
survey of published designs. See [execution evidence](template-targets-verification.md). There is no closed registry of every program.
Rows identify one relevant idea per source. They do not certify dialect
compatibility, performance, safety or feature parity. The last column is
a Cameo assessment. Only the Cameo examples in the verification record
were executed for this comparison.

## What should be emitted?

| Consumer | Deliverable | Where templates run |
| --- | --- | --- |
| Documentation, reports or HDL tools | Final text files | Build host only |
| Firmware using static tables | Generated headers or data | Build host only |
| .NET application rendering new normalized input | Standalone C# view for the portable profile | Ordinary compiled .NET code |
| Dynamic engineering report with full expressions | Cached TemplateProgram | Cameo runtime in the host |
| Existing Liquid templates | Checked compatibility template | Fluid in the host |
| Structured JSON or TOML | Config export or convert | Config resolver and serializer |

A generated source file and a rendered document have different consumers.
A .NET view still needs .NET. A rendered header or report carries no
template runtime. A second parser would also need agreement on name
resolution, arithmetic, source positions, culture and escaping. Use one
checked front end and explicit target capabilities.

## Survey

| Source | Design point | Cameo decision or gap |
| --- | --- | --- |
| [Jinja](https://jinja.palletsprojects.com/en/stable/templates/) | Macros, callers and inherited blocks | Named layouts and typed partials exist. Add caller slots and parent content. |
| [Liquid](https://shopify.github.io/liquid/tags/iteration/) | Loop offsets and limits | Index and empty branch ship here. Slice arguments remain open. |
| [Handlebars](https://handlebarsjs.com/guide/builtin-helpers.html) | Helpers, block context and @index | Use Cameo functions and an explicit index. Preserve lexical naming. |
| [Mustache](https://mustache.github.io/mustache.5.html) | Sections and inverted sections | Use boolean guards and loop else. Keep missing fields diagnostic. |
| [Go text/template](https://pkg.go.dev/text/template) | Pipelines, definitions and associated templates | Keep ordinary typed expressions. Consider dependency packages. |
| [Go html/template](https://pkg.go.dev/html/template) | Context-dependent escaping | High priority. HTML text encoding alone cannot select URL, script or CSS conventions. |
| [FreeMarker](https://freemarker.apache.org/docs/ref_directive_list.html) | List separators and empty fallback | Implemented streaming separators and fallback. |
| [Twig](https://twig.symfony.com/doc/3.x/tags/for.html) | Loop metadata and else | Zero-based index works. Add length and last with bounded lookahead where necessary. |
| [Django](https://docs.djangoproject.com/en/6.0/ref/templates/builtins/) | for/empty, cycle and regroup | Empty lists work. Evaluate grouping through Cameo collections. |
| [Scriban](https://github.com/scriban/scriban) | Script expressions and AST manipulation | Reuse the Cameo syntax tree. A rewriting API needs trivia preservation. |
| [Fluid](https://github.com/sebastienros/fluid) | Liquid-compatible rendering in .NET | Retain existing Liquid compatibility and its checks. |
| [Razor](https://learn.microsoft.com/en-us/aspnet/core/mvc/views/razor) | C# mixed with markup | Generate a standalone C# view, keep embedded logic in Cameo. |
| [EJS](https://ejs.co/) | JavaScript embedding and includes | Avoid exposing arbitrary host code. Consider a browser renderer only with consumers. |
| [Askama](https://askama.readthedocs.io/en/stable/template_syntax.html) | Typed contexts and raw text | Reuse schemas and compile-time checks. Literal blocks now preserve CSS. |
| [Thymeleaf](https://www.thymeleaf.org/doc/tutorials/3.1/usingthymeleaf.html) | Natural HTML templates and fragments | Consider an HTML-aware authoring tool with previews. |
| [Pug](https://pugjs.org/language/inheritance.html) | Extending, appending and prepending blocks | Overrides exist. Add parent content before adding shorthand. |
| [Tera](https://docs.rs/tera/latest/tera/) | Rust templating with filters | Compare filter ergonomics against Cameo method calls. |
| [Nunjucks](https://mozilla.github.io/nunjucks/templating.html) | Macros, imports, verbatim regions | Raw regions work. Namespaced imports are open. |
| [StringTemplate](https://www.stringtemplate.org/) | Model and view separation | Keep data bound separately, use a projection-only deployment profile. |
| [Saxon XSLT](https://www.saxonica.com/html/documentation12/xsl-elements/result-document.html) | Secondary result documents | Config generation owns file paths. Investigate explicit output manifests per item. |
| [Ansible](https://docs.ansible.com/ansible/latest/playbook_guide/playbooks_templating.html) | Inventory-driven rendering with Jinja | Use layered config resolution before rendering. |
| [Helm](https://docs.helm.sh/docs/chart_template_guide/functions_and_pipelines/) | Template functions and pipelines | Prioritize indentation-aware fragments for generated YAML. |
| [T4](https://learn.microsoft.com/en-us/visualstudio/modeling/code-generation-and-t4-text-templates) | Text transformation and source generation | Emit build-time artifacts and a reusable .NET renderer. |
| [MiniJinja](https://docs.rs/minijinja/latest/minijinja/) | Embedding and Jinja compatibility | Consider migration fixtures, keep one native evaluator. |
| [EEx](https://hexdocs.pm/eex/EEx.html) | Compilation to host expressions | Generate inspectable host source with an explicit supported subset. |
| [Quicktemplate](https://pkg.go.dev/github.com/valyala/quicktemplate) | Generation of Go renderers | Keep source generation opt-in and compare real deployable outputs. |
| [Closure Templates](https://github.com/google/closure-templates) | Cross-language rendering | Require shared conformance fixtures before adding a third backend. |
| [Mako](https://github.com/sqlalchemy/mako) | Python as a host language | Keep host integrations explicit and testable. |
| [Velocity](https://github.com/apache/velocity-engine) | Template engine for JVM applications | Publish simple text contracts for JVM consumers before adding another emitter. |
| [Blade](https://laravel.com/docs/blade) | Components and slots | Add typed slots for reusable report sections. |
| [SmartFormat](https://github.com/axuno/SmartFormat) | Pluralization and localization | Locale belongs in an explicit render policy. Preserve deterministic engineering output. |
| [ERB](https://docs.ruby-lang.org/en/master/ERB.html) | Embedding Ruby in text | Keep host statements outside templates. |
| [Haml](https://haml.info/docs/yardoc/file.REFERENCE.html) | Whitespace-sensitive markup | Prefer literal regions and explicit whitespace control for generated code. |
| [Slim](https://github.com/slim-template/slim) | Concise markup syntax | Use layouts for repetition without changing the source language. |
| [templ](https://pkg.go.dev/github.com/a-h/templ) | Go-based HTML components | Offer callable, typed components with HTML-specific checks. |
| [Hugo](https://github.com/gohugoio/hugo) | Static site generation | Add dependency-aware rebuilds for large sets of pages. |
| [Cookiecutter](https://github.com/cookiecutter/cookiecutter) | Project scaffolding | Use a reviewed multi-file manifest. Avoid implicit project hooks. |
| [Copier](https://github.com/copier-org/copier) | Project template rendering | Preserve user edits on regeneration through a preview and conflict policy. |
| [Jinja2Cpp](https://github.com/jinja2cpp/Jinja2Cpp) | C++ template embedding | Consider C++ only after measuring target requirements. |
| [Inja](https://github.com/pantor/inja) | Modern C++ templates | Generate static C++ data on the host for constrained consumers. |
| [Jsonnet](https://jsonnet.org/learning/tutorial.html) | Structured object composition | Keep structural data in the config layer. |
| [ytt](https://carvel.dev/ytt/docs/latest/) | YAML-aware templating | Validate generated structure through format-aware tools. |

## Reuse and deployment

* [Fluid.Core 3.0.1](https://github.com/sebastienros/fluid) is the existing
  MIT dependency. Keep the checked Liquid profile. Translating Cameo into
  Liquid would require a second implementation of Cameo type and format
  semantics. It also leaves a renderer dependency on the consuming side.
* [Scriban 7.6.1](https://github.com/scriban/scriban/releases/tag/7.6.1)
  ([BSD-2-Clause](https://raw.githubusercontent.com/scriban/scriban/7.6.1/license.txt)) is an option for a .NET application needing its own script
  model. It would introduce a second runtime and expression language.
* [Handlebars.js 4.7.10](https://github.com/handlebars-lang/handlebars.js/releases/tag/v4.7.10)
  (MIT) supports [precompilation](https://handlebarsjs.com/guide/installation/precompilation.html)
  with a client runtime. That is a plausible browser option. It does not
  supply an independent .NET view over normalized JSON.
* [Askama](https://askama.rs/en/stable/) demonstrates compile-time template
  checks for Rust. [Razor](https://learn.microsoft.com/en-us/aspnet/core/mvc/views/razor)
  serves .NET markup applications. Wrapping either would change the accepted
  source language and introduce a toolchain for consuming Cameo expressions.
* The portable experiment uses .NET SDK 11.0.100 and built-in
  [JsonElement](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsonelement)
  and [HtmlEncoder](https://learn.microsoft.com/en-us/dotnet/api/system.text.encodings.web.htmlencoder).
  No package, browser runtime, C++ dependency, or vendor code was added.
  The cost is maintaining the projection subset. Require a shared output
  fixture before extending it. Reconsider adoption or upstream contributions
  when a host actually needs another dialect.

## Delivery against the six priorities

The table above describes the original assessment. The following local
examples exercise the delivered features. See the [verification record](template-roadmap-verification.md)
for test scope, platform limits and measured results.

| Priority | Delivered example | Current limit |
| --- | --- | --- |
| Context | [Checked markup](../examples/config/contexts.cameot) | Conservative fragment grammar, no general HTML sanitization |
| Components | [Caller slots and parent content](../examples/config/component.cameot) | One scalar value per named slot |
| Standalone | [Period calculation](../examples/config/math-view.cameot) | Portable operator subset, general calls require the VM |
| Generation | [Incremental manifest](../examples/config/incremental.json) | Opt-in reuse for stable deterministic inputs, no crash journal |
| Editor | [Preview sample](../examples/config/localized.cameot) | Explicit locales and integer one/other rules |
| Browser | [Interactive clock report](../examples/config/browser.html) | Plain text projections, no template parsing or VM in the browser |

The context checker takes inspiration from [Go's contextual model](https://pkg.go.dev/html/template)
and deliberately restricts the accepted markup. It uses platform HTML and
JSON encoders. Files are fingerprinted with [.NET SHA-256](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.sha256.hashdata).
The preview reuses the [VS Code API](https://code.visualstudio.com/api/references/vscode-api)
and [CultureInfo](https://learn.microsoft.com/en-us/dotnet/api/system.globalization.cultureinfo).
Full [MessageFormat](https://github.com/jeffijoe/messageformat.net) remains
an alternative for languages with more categories. For the browser, generating
direct field reads lets the same Cameo checker validate source at build time.
The delivered classic script needs no npm dependencies, client-side parser
or dynamic compilation. None of this establishes universal dialect parity.

## Original priorities after the first portable release

1. **Context and output correctness.** Treat HTML text, quoted attributes,
   URL components, JavaScript strings, CSS and structured data separately.
   Reject ambiguous placement and test malformed markup, Unicode, quotes
   and mismatched fragments. Do not infer safety from the HTML flag.
2. **Component reuse.** Add caller-provided typed blocks and parent content,
   with duplicate and unused argument diagnostics. Preserve source positions
   across files. Exercise the same report from CLI and editor.
3. **Target coverage.** Grow portable projections toward typed partials and
   arithmetic only behind differential results. Test numeric extremes,
   rounding and units. Never choose a VM fallback implicitly.
4. **Large generators.** Add indentation-preserving includes, dependency
   manifests and a preview of changed files. Test interrupted writes and
   unchanged outputs with a representative register bank.
5. **Tooling and localization.** Preview sample data, surface target
   diagnostics in the editor, and make locale and plural rules explicit
   without changing default engineering formats.
6. **Additional runtimes.** Require a real browser or embedded rendering
   workload before maintaining another emitter. Measure build time, size,
   first render and steady-state costs using identical outputs. Keep
   large template parsing off constrained devices.

The roadmap deliberately excludes unrestricted host execution, automatic
dialect translation, and silent missing-value substitution. Those would
conflict with checked and reproducible configuration generation.

## Executed comparison

See the [five-engine register benchmark](../benchmarks/templates/README.md) for output checks, measured ranges and limitations.

[Verification results](template-quality.md) include the generated output comparisons, grammar replay, locale mutation study and coverage scope.
