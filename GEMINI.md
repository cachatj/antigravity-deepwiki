# GEMINI.md

## 1. Tech Stack & Architecture
- **Backend**: .NET 10 (`net10.0`) ASP.NET Core Minimal APIs (`Making.AspNetCore`), EF Core 10 (SQLite & PostgreSQL), Serilog, LibGit2Sharp, ModelContextProtocol.AspNetCore, Google.GenAI, Microsoft.Extensions.AI.OpenAI, OpenAPI + Scalar.
- **Frontend (`web/`)**: Next.js 16 (App Router, `output: 'standalone'`), React 19, TypeScript (`strict: true`), Tailwind CSS v4, `next-intl`, Radix UI, Vitest + Testing Library + `fast-check`.
- **Deployment**: Docker Compose (`compose.yaml`) + `Makefile` (`opendeepwiki` API on `:8080`, `web` frontend on `:3000` proxying via `API_PROXY_URL`).
- **Scope note**: Active development targets `OpenDeepWiki.sln` and `web/`. Unreferenced root files from `deepwiki-open` (`api/`, root `package.json`, `src/app/`, `src/components/`, `tests/unit/`, `pytest.ini`) are legacy/unused by the solution and Docker setup.

## 2. Key Directories & Entry Points
- `src/OpenDeepWiki/` — Main ASP.NET Core API (`Program.cs`), `Endpoints/`, `Services/`, `Agents/`, `Chat/`, `MCP/`, `Models/`, `Infrastructure/`, `prompts/`, `skills/`.
- `src/OpenDeepWiki.Entities/` — Domain entity models.
- `src/OpenDeepWiki.EFCore/` — Shared EF Core `MasterDbContext` and `IContext`.
- `src/EFCore/OpenDeepWiki.Sqlite/` & `src/EFCore/OpenDeepWiki.Postgresql/` — Provider-specific DbContexts.
- `framework/` — Caching abstractions, in-memory cache, and DI (`OpenDeepWiki.Cache.*`).
- `web/` — Next.js App Router app (`app/`, `components/`, `hooks/`, `contexts/`, `i18n/`, `lib/`, `types/`, `next.config.ts`).
- `tests/OpenDeepWiki.Tests/` — Backend xUnit + FsCheck test project.

## 3. Common Build, Test & Lint Commands
- **Backend**:
  - Build: `dotnet build OpenDeepWiki.sln`
  - Run API: `dotnet run --project src/OpenDeepWiki/OpenDeepWiki.csproj`
  - Test: `dotnet test tests/OpenDeepWiki.Tests/OpenDeepWiki.Tests.csproj`
- **Frontend (`cd web`)**:
  - Install: `npm install`
  - Dev server: `npm run dev`
  - Production build: `npm run build`
  - Lint: `npm run lint` (ESLint via `eslint.config.mjs`)
  - Test: `npm test` (`vitest --run`) or `npm run test:watch`
- **Docker / Make**:
  - `make build`, `make dev`, `make up`, `make down`, `make logs`

## 4. Code Style & Conventions
- **C#**: 4-space indentation; `Nullable` and `ImplicitUsings` enabled (`Directory.Packages.props`); `PascalCase` for types/methods, `I*` for interfaces, `*Async` for async methods. `.editorconfig` suppresses `OPENAI001`; `Directory.Build.props` sets `TreatWarningsAsErrors=false`.
- **TypeScript / React (`web/`)**: 2-space indentation; `strict: true`; `@/*` path alias maps to `web/`; `kebab-case` file names (e.g., `header-search-box.tsx`, `use-mobile.ts`); `PascalCase` components; `camelCase` functions/variables.
- **Secrets & Config**: Never commit secrets or `.env` values. Configure API keys and DB settings via `.env`, `compose.yaml`, or `src/OpenDeepWiki/appsettings*.json`.
