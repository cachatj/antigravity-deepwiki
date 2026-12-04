# Antigravity DeepWiki (OpenDeepWiki)

AI-powered codebase wiki generator, interactive repository Q&A assistant, architecture mind-map & codemap explorer, and MCP server — built on **.NET 10** and **Next.js 16**.

## Features

- **Automated Wiki Generation**: Analyzes Git repositories (remote or local bind-mounted directories) to build structured documentation catalogs and Markdown pages with Mermaid diagrams and KaTeX math rendering.
- **Interactive AI Chat & DeepResearch**: Streaming repository Q&A assistant with tool calling (`GitTool`, `DocReadTool`, MCP tools, skills) and multi-step research mode.
- **Mind Maps & Codemaps**: Visual architecture mind maps and interactive symbol/call-flow codemaps with source code viewing.
- **HTML & Markdown Export**: Export generated repository wikis as portable HTML/ZIP bundles.
- **MCP Server**: Built-in Model Context Protocol endpoints at `/api/mcp` and `/api/mcp/{owner}/{repo}` for IDE/agent integrations.
- **Multi-Provider AI Support**: Supports Google Gemini (`Google.GenAI`), OpenAI, OpenAI Responses, Anthropic-compatible endpoints, Azure OpenAI, and local LM Studio.
- **Admin Dashboard**: Manage repositories, live processing logs, models, MCP providers, skills, users, roles, departments, and system settings.

## Architecture

- **`src/OpenDeepWiki/`** — ASP.NET Core Minimal APIs (`Program.cs`), endpoints (`Endpoints/`), AI agents & tools (`Agents/`), wiki/codemap/chat/admin services (`Services/`), MCP server (`MCP/`), and prompt templates (`prompts/`).
- **`src/OpenDeepWiki.Entities/`** & **`src/OpenDeepWiki.EFCore/`** — Domain models and shared EF Core `MasterDbContext` (`IContext`).
- **`src/EFCore/OpenDeepWiki.Sqlite/`** & **`src/EFCore/OpenDeepWiki.Postgresql/`** — Provider-specific EF Core DbContexts and migrations.
- **`framework/`** — Cache abstractions (`OpenDeepWiki.Cache.*`).
- **`web/`** — Next.js 16 App Router frontend (`app/`, `components/`, `hooks/`, `lib/`, `i18n/`) proxying `/api/*` to the backend via `API_PROXY_URL`.
- **`tests/OpenDeepWiki.Tests/`** — xUnit + FsCheck test suite.

## Quick Start

### Option 1: Docker Compose (Recommended)

1. Create a `.env` file from the template and add your API key(s):
   ```bash
   cp .env.example .env
   ```
2. Optional: If mounting local repositories into the backend container, place your personal volume mounts in a gitignored `compose.override.yaml` file.
3. Build and start the stack (`opendeepwiki` API on `:8080`, `web` frontend on `:3000`):
   ```bash
   make build
   make up
   ```
   Or use `make dev` to run in the foreground with logs, `make down` to stop, and `make logs` to tail container logs.

### Option 2: Local Development

**Backend (.NET 10):**
```bash
dotnet build OpenDeepWiki.sln
dotnet run --project src/OpenDeepWiki/OpenDeepWiki.csproj
```
In development mode, OpenAPI and Scalar API docs are available at `/v1/scalar`.

**Frontend (`web/`):**
```bash
cd web
npm install
API_PROXY_URL=http://localhost:5265 npm run dev
```

On macOS, `launch-web.command` also starts both services together for local development.

## Environment Variables

See [`.env.example`](.env.example) and [`compose.yaml`](compose.yaml) for full examples. Key settings:

| Variable | Description | Default / Example |
|---|---|---|
| `DB_TYPE` | Database provider (`sqlite` or `postgresql`) | `sqlite` |
| `CONNECTION_STRING` | Database connection string | `Data Source=/data/opendeepwiki.db` |
| `REPOSITORIES_DIRECTORY` | Local storage path for cloned repositories | `/data` |
| `JWT_SECRET_KEY` | JWT signing secret (override in production) | — |
| `CHAT_REQUEST_TYPE` | Global chat provider (`OpenAI`, `OpenAIResponses`, `Anthropic`, `AzureOpenAI`, `Gemini`, `LMStudio`) | `OpenAI` |
| `ENDPOINT` / `CHAT_API_KEY` | Endpoint and API key for the global chat client | — |
| `WIKI_CATALOG_REQUEST_TYPE` / `WIKI_CATALOG_MODEL` / `WIKI_CATALOG_API_KEY` | Provider, model, and key for catalog generation | `Gemini` / `gemini-4-neon` |
| `WIKI_CONTENT_REQUEST_TYPE` / `WIKI_CONTENT_MODEL` / `WIKI_CONTENT_API_KEY` | Provider, model, and key for content generation | `Gemini` / `gemini-4-neon` |
| `WIKI_PARALLEL_COUNT` | Parallel document generation workers | `3` |
| `MCP_ENABLED` | Enable built-in MCP server endpoints | `true` |
| `API_PROXY_URL` | Backend URL used by the Next.js server proxy | `http://opendeepwiki:8080` |

## Testing & Linting

```bash
# Backend unit & property tests (xUnit + FsCheck)
dotnet test tests/OpenDeepWiki.Tests/OpenDeepWiki.Tests.csproj

# Frontend typecheck, lint, and tests (Vitest)
cd web
npx tsc --noEmit
npm run lint
npm test
```

## Additional Guides

- [`CLAUDE.md`](CLAUDE.md) and [`GEMINI.md`](GEMINI.md) — Developer & AI assistant repository guidelines.
- [`README_prompt_customization_guide.md`](README_prompt_customization_guide.md) — Prompt template customization notes.
- [`README_JC_walkthrough.md`](README_JC_walkthrough.md) — Local verification walkthrough.

## License

MIT — see [LICENSE](LICENSE).
