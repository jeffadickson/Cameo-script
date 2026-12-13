# Register rendering benchmark

CTPL-022 uses 512 register assignments. All drivers check every render against
independently constructed text, including the trailing LF. Each precompiles,
warms for 40 calls and measures nine batches of 20, including string comparison.
Elapsed microseconds per render, WSL Ubuntu 24.04, .NET 11.0.100 Release,
Python 3.12.3 and Node 18.19.1, base 9cd7717. Two consecutive trials on a
shared machine gave the following medians (min to max batch means).

| Engine | First | Repeat |
|---|---:|---:|
| Cameo VM | 17708 (14829–22660) | 26474 (18077–29632) |
| [Fluid Liquid](https://github.com/sebastienros/fluid) 3.0.1 | 654 (602–923) | 992 (948–1257) |
| [Scriban](https://github.com/scriban/scriban) 7.6.1 | 2614 (1909–3071) | 2406 (1920–2855) |
| [Jinja](https://jinja.palletsprojects.com/en/stable/api/) 3.1.6 | 96 (54–103) | 122 (105–140) |
| [Handlebars](https://handlebarsjs.com/guide/) 4.7.10 | 130 (67–350) | 267 (191–503) |

Reproduce from this directory with `dotnet run -c Release`, `python3 jinja.py`
in a Jinja 3.1.6 environment, then `node handlebars.cjs /absolute/path/to/dist/handlebars.js`
using the npm release. Repeat with `dotnet run -c Release --no-build`.
The external engines are benchmark-only. Use the official Jinja runtime
and Handlebars distribution to avoid port-specific interpretation.

This measures each public warm render path for plain ASCII strings. Cameo
revalidates the schema and materializes VM data on each call. Other engines
use native prebuilt models with no schema check. Startup, generation, HTML,
large writes and allocations are outside scope. Profile validation and binding
before optimizing the loop. Neither run isolates the cost of a particular stage.
No driver coverage was collected.
