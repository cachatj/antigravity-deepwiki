# DeepWiki rebuild assessment

Dec 5, 2026 · Review of cachatj/antigravity-deepwiki

## Bottom line

**Rebuild. Use this repo as a spec and parts bin, not as a base.** The flakiness is not mainly the C# language. It comes from two design choices: (1) the LLM is asked to *save its own output by calling tools* (WriteCatalog, WriteDoc), and (2) the app is built as a multi-user web platform when you need a single-user doc generator. Porting that same design to Python would be just as flaky. The rebuild has to change the design, and once you do that, very little of the .NET code is worth carrying.

**Primary output (revised): one self-contained HTML file.** A Wikipedia-style site with sidebar navigation, search, pre-rendered diagrams, math, highlighted code and cross-links, where every script, style, font and image is inlined. It opens from disk with no server and no internet. Markdown is only the intermediate format. VS Code shows the same file as a bonus.

**Target stack (revised): Python with Google ADK.** One Python CLI scans the repo, generates the wiki, renders the diagrams and writes `wiki.html`. The page's look and behavior come from a viewer template: one HTML file built once from your existing React components and shipped inside the Python package. At export time Python only fills that template with content, so building a wiki needs no Node. TypeScript is used only for the small VS Code extension.

## What the current codebase decided

| Area | Decision | Size / evidence |
| --- | --- | --- |
| Platform | ASP.NET Core (.NET 10) API + Next.js 16 SSR frontend + Docker Compose | \~48k lines C#, \~33k lines TS |
| Scope | Multi-tenant: JWT auth, OAuth, users, roles, departments, orgs, admin dashboard, bookmarks, recommendations | Services/Admin alone is 20 files |
| Storage | EF Core with SQLite or Postgres, two sets of migrations; catalog and pages are DB rows | `CatalogStorage.cs`, `DocCatalog` entity |
| LLM plumbing | Microsoft.Extensions.AI (a 9.9 **preview** package on .NET 10), hand-written `AgentRunner` tool loop, hand-written `GeminiChatClient` (thought-signature handling) | Your own plan doc records a fatal `TypeLoadException` from this stack |
| Catalog generation | Tool-calling agent explores repo with ListFiles/ReadFile/Grep, must finish by calling `WriteCatalog` | `WikiGenerator.cs` retries when "agent finished without writing catalog items" |
| Page generation | One agent per catalog item, 3 in parallel, must finish by calling `WriteDoc` | Retries on "agent finished without calling WriteDoc", up to 5 request retries x page retries x 60-min timeout |
| Output repair | 856-line `StructuredOutputRepair` to fix malformed JSON/XML from models | A symptom, not a feature |
| Prompts | Very long: content-generator 35 KB, incremental-updater 27 KB | Instructions compete; long tool loops drift |
| Chat | No retrieval index; chat is an agent that greps the repo and reads docs via tools, plus MCP and skills | `ChatAssistantService.cs` |
| Offline | Afterthought: content lives in the DB, so offline needs a 595-line HTML export service | `WikiHtmlExportService.cs` |
| Background work | DB-backed processing worker, incremental update worker, processing-log subsystem (\~900-line formatter) | Lots of code to observe failures rather than prevent them |

## What is causing the flaky behavior (most to least likely)

1. **The model is responsible for persisting results.** If the model stops early, hits the round-trip cap, or emits a slightly wrong tool argument, nothing gets saved. The code then retries, waits, and wraps up, which is exactly the "sometimes works" pattern you describe.
2. **Fragile .NET AI layer.** Preview packages, a custom Gemini adapter, and a custom tool loop mean every provider API change (thought signatures, function-call formats, model renames) breaks something. Your commit history is full of these fixes.
3. **Unbounded agent exploration.** Each page is an open-ended tool loop over the repo, so cost, time and quality vary run to run, and parallel workers trigger 429 rate limits.
4. **Oversized prompts** that mix writing guidance with tool-use mandates.
5. **Too many moving parts per run:** DB, migrations, Docker volumes, Next.js proxy, auth, two background workers. Any one can fail independently of the LLM.

## Recommendation: a deterministic pipeline that ends in one HTML file

The core change is: **code decides what context the model sees, and the model's reply is the output.** No "please call WriteDoc". The program writes the file, then compiles everything into `wiki.html`.

### What the exported file contains

- **Layout:** Wikipedia-style. Catalog tree on the left, page in the middle, "On this page" outline on the right, breadcrumbs, previous/next, a "Relevant source files" box at the top of each page, and see-also links between pages.
- **Routing:** all content is embedded as one JSON payload, with hash routing (`#/architecture/agents`), so links, bookmarks and the back button work from `file://`.
- **Diagrams:** Mermaid is rendered to inline SVG at build time in headless Chromium. The file doesn't carry the 2 to 3 MB Mermaid runtime, diagrams can't break when someone opens the file, and a diagram that fails to render is caught at build time and sent back to the model once to fix. SVGs get click-to-zoom.
- **Code:** highlighted at build time with Pygments into static HTML, with links to the source file and line (GitHub when the remote is known, otherwise the local path).
- **Math:** KaTeX bundled inside the viewer template, with its CSS and fonts inlined.
- **Search:** the viewer builds a MiniSearch index from the embedded pages when the file opens, which takes well under a second for a few hundred pages, so search is instant and offline.
- **Theme and print:** light/dark toggle and a print stylesheet, so "Save as PDF" also works.
- **Chat panel (optional, degrades gracefully):** on load it looks for `wiki serve` on localhost. If it finds it, you get full chat with answers that link to pages and files. If not, the panel says "Start `wiki serve` to chat" and points to search. Nothing else in the file depends on it.
- **Size:** a few MB for a medium repo, mostly text and SVG.

### Target stack

- **Language:** Python 3.12, one package installed with `uv tool install`, with commands `wiki build`, `wiki export`, `wiki serve` and `wiki mcp`.
- **LLM framework: Google ADK for Python** (`google-adk`), the most mature ADK. Each step is an `LlmAgent` whose reply is the result: the catalog agent has a Pydantic `output_schema`, each page agent returns Markdown into session state through `output_key`, and your code writes the files. Do **not** give generation agents a "finish" or "save" tool to call; that recreates today's `WriteDoc` problem. `ParallelAgent` or an asyncio semaphore runs the pages. ADK's dev UI (`adk web`) lets you watch each agent's prompts and replies.
- **Models:** Gemini built in; Ollama, LM Studio, OpenAI and Anthropic through ADK's `LiteLlm` wrapper, so offline use needs no adapter code of your own.
- **Code understanding:** `git ls-files` plus ignore rules, and `tree-sitter` (via `tree-sitter-language-pack`) for a repo map of symbols per file.
- **Intermediate files:** `.wiki/catalog.json` (your schema plus `sources` and `summary`), `.wiki/pages/*.md`, `.wiki/manifest.json` (hashes for incremental rebuilds). They keep rebuilds incremental and diffs reviewable; they are not the deliverable.
- **Exporter:** `markdown-it-py` turns Markdown into HTML, Pygments highlights code, and Playwright for Python renders each Mermaid diagram to SVG in headless Chromium. The result is embedded as JSON into the viewer template to produce `wiki.html`.
- **Viewer template:** a small React app (Vite + `vite-plugin-singlefile`) kept in a `viewer/` folder of the same repo. You rebuild it only when you change the look; the built single HTML file is committed into the Python package.
- **Chat:** `wiki serve`, a small local FastAPI server running an ADK chat agent with tools to search pages, read a page, read a file and grep, over local embeddings (for example Ollama `nomic-embed-text`) stored in one SQLite file. Answers cite pages and file paths. The same tools are exposed as an MCP server (`wiki mcp`).
- **VS Code (bonus):** a thin TypeScript extension that opens the same `wiki.html` in a webview, adds a catalog tree view, and registers an `@wiki` chat participant that talks to `wiki serve`.

### Python vs TypeScript

Python is the better fit for you. Python ADK is the most complete ADK, `LiteLlm` covers offline local models with no adapter, and the scanning and retrieval libraries are stronger. TypeScript's only real advantages are that the viewer and VS Code extension are JavaScript anyway, and the extension could call the generator in-process. The viewer template removes most of that: JavaScript is limited to the viewer, which you build rarely, and the thin extension, while everything that runs on each build is Python.

### Why not Rust

Run time is dominated by LLM calls, not by your code, so Rust buys almost no speed. Its LLM ecosystem is thin, so you would be hand-writing provider adapters again, which is the very problem you have now.

### The one alternative

**All TypeScript with ADK for TypeScript** (`@google/adk`). One language end to end and the VS Code extension can call the generator directly. The cost: only Gemini is built in, so offline models need a hand-written adapter, and that ADK is younger than the Python one.

### Build pipeline

1. **Scan (no LLM):** `git ls-files` + ignore rules, a tree-sitter repo map, README and manifest files, entry points.
2. **Catalog (one LLM call):** structured output into the Pydantic catalog model. The code checks that every `sources` path exists; on failure it retries once with the errors included.
3. **Pages (one LLM call each):** code assembles context from the page's source files plus the repo map; the model returns Markdown with one or two Mermaid diagrams where they help. Bounded concurrency with rate-limit backoff. Pages whose source hashes and prompt version are unchanged are skipped, which makes updates incremental.
4. **Diagram check:** every Mermaid block is rendered. A failure goes back to the model once with the error; if it still fails, it shows as a code block with a warning instead of breaking the page.
5. **Export:** Markdown to HTML, SVG diagrams and highlighted code are embedded into the viewer template as `wiki.html`.
6. **Chat index (only for chat):** chunk code and pages, embed locally.

## What to salvage

- **Keep:** the catalog prompt's design principles (`catalog-generator.md`), the catalog schema (`CatalogItem`: title, path, order, children), the mindmap prompt, and the useful writing guidance in `content-generator.md` cut down to roughly 5 to 8 KB with all tool-call instructions removed.
- **Keep from `web/`:** the Markdown rendering styles, the catalog sidebar, code viewer, theme toggle and chat panel. They are already React, so they move into the `viewer/` template with only the Next.js routing and data fetching removed. `fumadocs-ui` is tied to Next.js, so reuse its look rather than the package.
- **Keep as a spec:** `GitTool`'s ignore and file-listing rules, and `WikiHtmlExportService.cs` as a checklist of what the old export included.
- **Drop:** auth, OAuth, users, orgs, roles, admin dashboard, EF Core and both DB providers, processing-log subsystem, background workers, `StructuredOutputRepair`, custom Gemini client, Next.js SSR, Docker.

## Phased plan

1. **Spike (2 to 3 days):** `wiki build` on one of your real repos produces `.wiki/` and a basic `wiki.html` with sidebar, pages and rendered diagrams. Open it offline and compare it with the current app.
2. **Site polish (about a week):** port the `web/` components, add search, page outline, source links, dark mode and incremental rebuilds.
3. **Chat + MCP:** `wiki serve`, the chat panel with its offline fallback, Ollama for fully local use.
4. **VS Code extension:** the same `wiki.html` in a webview, a tree view, `@wiki` chat.
5. **Optional extras:** mind map page (Mermaid mindmap as SVG) and codemap, only after the core is solid.

Start it in a new repo and freeze this one as reference.

## Sources

- [ADK for Python (google/adk-python)](https://github.com/google/adk-python)
- [ADK for TypeScript (google/adk-js)](https://github.com/google/adk-js)
- [Introducing ADK for TypeScript](https://developers.googleblog.com/en/introducing-agent-development-kit-for-typescript-build-ai-agents-with-the-power-of-a-code-first-approach/)
- [vite-plugin-singlefile](https://npmjs.com/package/vite-plugin-singlefile)
- [mermaid-cli](https://www.github.com/mermaid-js/mermaid-cli)
- [CodeWiki paper: repository-level documentation at scale](https://arxiv.org/html/2510.24428v1)
