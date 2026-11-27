# MyFinanceWithAgentSkill

A personal-finance web app (transactions, budgets, receipts, savings goals, monthly summaries) whose
**real purpose is to demonstrate [Microsoft Agent Framework's Skills feature](https://learn.microsoft.com/en-us/agent-framework/agents/skills?pivots=programming-language-csharp)
end-to-end** — one finance feature per skill-source type, wired into a real Blazor chat UI with streaming,
tool-call approval, and an activity log you can watch.

📖 The full technical specification — data model, every design decision, verification checklist — lives in
[`docs/spec.md`](docs/spec.md). This README is an orientation; `spec.md` is the source of truth.

## Why four different skill types?

Each finance feature deliberately uses a *different* Agent Framework skill source, on purpose:

| Feature | Skill type | Where it lives |
|---|---|---|
| Transactions & budgeting, currency exchange rates | Class-based (`AgentClassSkill<T>`) | `src/FinanceApp.Skills/Budgeting/BudgetSkill.cs`, `src/FinanceApp.Skills/ExchangeRates/ExchangeRateSkill.cs` |
| Receipt OCR | Code-defined / inline (`AgentInlineSkill`, built per upload) | `src/FinanceApp.Skills/ReceiptOcr/ReceiptOcrSkillFactory.cs` |
| Savings / investment goals | File-based (`SKILL.md` + `references/` + scripts) | `skills/savings-goals/`, `skills/savings-calculator/` |
| Monthly summary, goals progress, emergency fund, debt payoff | MCP-based (standing HTTP MCP server, JWT bearer) | `src/FinanceApp.McpServer/` |

`exchange-rates` (`ExchangeRateSkill`, added with multi-currency support) is a *second* class-based skill
alongside `budgeting`, not a fifth skill type. It looks up live rates from
[Frankfurter](https://frankfurter.dev/) (no API key) and touches no per-user data. Each user picks a
**Preferred Currency** (USD / THB / EUR / GBP / JPY) on `/Account/Manage`. Budgeting amounts are shown in
that currency, and receipt OCR records the currency it detects on the receipt.

## Tech stack

- **Runtime**: .NET 11 (RC SDK), new `.slnx` solution format
- **UI**: Blazor Server (Interactive Server render mode) + [MudBlazor](https://mudblazor.com/) 9.8.0;
  [Markdig](https://github.com/xoofx/markdig) 1.3.2 (`.UseAdvancedExtensions().DisableHtml()`) renders
  assistant messages as sanitized markdown/tables
- **Data**: PostgreSQL via `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.3, ASP.NET Core Identity
  (`Microsoft.AspNetCore.Identity.EntityFrameworkCore` 10.0.12, `IdentityDbContext<ApplicationUser>`)
- **Agents / skills**: `Microsoft.Agents.AI` + `Microsoft.Agents.AI.Harness` 1.22.0 (`HarnessAgent`,
  `AgentSkillsProviderBuilder`), `Microsoft.Extensions.AI` 10.10.0 (`IChatClient` abstraction)
- **AG-UI chat (experimental, prerelease)**: `Microsoft.AspNetCore.Components.AI` 0.1.0-preview (Blazor
  `ChatPage`, `MessageList`, `UIAgent`, content blocks), `AGUI.Client` 1.0.1,
  `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore` 1.26.0-preview (`MapAGUIServer`). See
  [AG-UI chat](#ag-ui-chat-microsoftaspnetcorecomponentsai)
- **LLM providers** (switched by config, one `IChatClient` construction path for all 5):
  - Azure OpenAI / OpenAI — `Microsoft.Extensions.AI.OpenAI` + `OpenAI` 2.14.0
  - Ollama — `OllamaSharp` 5.4.30
  - Gemini — `Google_GenerativeAI.Microsoft` 3.6.7
  - Anthropic — `Anthropic.SDK` 5.10.0 (used directly; the Microsoft Agent-level Anthropic package is
    agent-only, not chat-client-level)
- **MCP**: `ModelContextProtocol` / `ModelContextProtocol.AspNetCore` + `Microsoft.Agents.AI.Mcp`
  1.22.0-alpha, `System.IdentityModel.Tokens.Jwt` 8.23.0 for bearer tokens
- **Testing**: xUnit, `Microsoft.EntityFrameworkCore.InMemory`, `Microsoft.AspNetCore.Mvc.Testing`
  (`WebApplicationFactory<Program>`) — **no Testcontainers, no Docker/Postgres/LLM required** to run the
  suite (see [Testing](#testing) below)

Multi-provider `ChatClientFactory` is ported from a sister project's pattern
(`github.com/pingkunga/gitea-aihook`).

## System overview

Five projects under `src/` plus four test projects. Arrows point from a project to what it references.
At runtime there are three processes (`web`, `mcpserver`, `postgres`) and one external LLM provider.

```mermaid
flowchart LR
    Browser(["Browser<br/>Blazor Server circuit"])

    subgraph Runtime["Runtime (docker compose: web, mcpserver, postgres)"]
        Web["FinanceApp.Web<br/>Blazor Server host<br/>Chat.razor, AG-UI pages, /agui/*<br/>owns EF migrations :8080"]
        Mcp["FinanceApp.McpServer<br/>standing HTTP MCP service<br/>JWT bearer, read-only DB :5299"]
        PG[("PostgreSQL :5432")]
    end

    LLM[["LLM provider<br/>Azure / OpenAI / Ollama / Gemini / Anthropic"]]
    FX[["api.frankfurter.dev<br/>exchange rates"]]
    Py["python subprocess<br/>savings-calculator scripts"]

    Browser <-->|"SignalR + SSE (AG-UI)"| Web
    Web -->|"IChatClient"| LLM
    Web -->|"short-lived JWT, resources/read"| Mcp
    Web -->|"EF Core"| PG
    Mcp -->|"EF Core (read-only)"| PG
    Web -->|"HttpClient"| FX
    Web -->|"SubprocessScriptRunner"| Py

    subgraph Libs["Class libraries"]
        Skills["FinanceApp.Skills<br/>BudgetSkill, ExchangeRateSkill (class-based)<br/>ReceiptOcrSkillFactory (inline)"]
        AI["FinanceApp.AI<br/>ChatClientFactory, AgentFactory<br/>skill activity + approval policy"]
        Core["FinanceApp.Core<br/>entities, FinanceDbContext<br/>repositories, CurrencyFormatter"]
    end

    Web --> Skills
    Web --> AI
    Web --> Core
    Skills --> AI
    Skills --> Core
    Mcp --> Core

    subgraph Tests["tests/"]
        T1["Skills.Tests"]
        T2["AI.Tests"]
        T3["McpServer.Tests"]
        T4["Web.Tests"]
    end

    T1 -.-> Skills
    T2 -.-> AI
    T3 -.-> Mcp
    T4 -.-> Web
```

Rules the layout enforces:
- `Core` references nothing else. `AI` references no other project and has no ASP.NET dependency.
- `McpServer` references only `Core`, so it cannot see the agent or any skill code. It is a separate process
  that never migrates the database.
- `Web` is the only project that wires everything together (agent, skills, MCP client, AG-UI endpoints).
- The four skill-source types reach the agent differently: class-based and inline live in `Skills`
  (in-process), file-based skills are read from `skills/` and run through a Python subprocess, and MCP-based
  skills come over HTTP from `McpServer`.

## Project structure

```
src/
  FinanceApp.Core/        Domain entities (incl. ApplicationUser : IdentityUser<Guid>), IdentityDbContext,
                           repositories (BudgetRepository, MonthlySummaryRepository, SavingsGoalRepository),
                           IExchangeRateService, CurrencyFormatter (supported currencies + formatting).
                           Referenced by Web and McpServer; references nothing else.
  FinanceApp.AI/           ChatClientFactory (multi-provider -> IChatClient), AgentFactory
                           (IChatClient -> AIAgent), SkillActivity.cs (SkillActivityExtractor,
                           SkillActionClassifier, SkillApprovalPolicy), SkillCallLogging (logs every
                           skill call + result). No ASP.NET dependency.
  FinanceApp.Skills/       BudgetSkill + ExchangeRateSkill (class-based), ReceiptOcrSkillFactory (inline),
                           SubprocessScriptRunner (backs the file-based skill's Python scripts).
                           No ASP.NET dependency -> plain-async unit-testable.
  FinanceApp.McpServer/    Standing ASP.NET Core HTTP service, JWT-bearer auth. McpSkillRegistry +
                           IMcpSkillResourceHandler per skill; hosts skills/monthly-summary,
                           skills/goals-progress, skills/emergency-fund, skills/debt-payoff-strategies.
                           McpResourceReadLogging logs every resources/read.
                           Read-only against the shared Postgres DB — never migrates.
  FinanceApp.Web/          Blazor Server host. Owns all EF migrations. ChatSessionService, Chat.razor,
                           AgentActivityLog.razor, ReceiptUpload.razor, Goals.razor, Transactions.razor,
                           Budgets.razor. FrankfurterExchangeRateService (IExchangeRateService over
                           HttpClient), McpSkillsExtractionDirectory (per-session temp dir for MCP archive
                           skills, deleted when the session ends). AG-UI chat: Components/Pages/Agui*.razor,
                           Components/AgUi/ (approval card, tool chip, skill cards), Services/AgUi/ (/agui/*
                           endpoints, token, chat clients, Persistence/ for saving chats in Postgres).

tests/
  FinanceApp.Skills.Tests/    BudgetSkill, ExchangeRateSkill, ReceiptOcrSkillFactory, SubprocessScriptRunner,
                               CurrencyFormatter + repository tests (EF Core InMemory, no LLM, no Docker)
  FinanceApp.AI.Tests/        File-based skill round-trip tests (scripted IChatClient against real
                               skills/ content), approval policy, activity extraction, skill-call logging
  FinanceApp.McpServer.Tests/ MCP handler + real subprocess-over-HTTP + WebApplicationFactory tests,
                               client-side archive download (AgentMcpSkillsSourceTests)
  FinanceApp.Web.Tests/       FrankfurterExchangeRateService (fake HTTP handler), McpSkillsExtractionDirectory

skills/                          File-based skill content (bundled into FinanceApp.Web)
  savings-goals/SKILL.md + references/{compound-interest,fifty-thirty-twenty}.md
  savings-calculator/SKILL.md + references/formula.md + scripts/{project-savings,project-debt-payoff}.py

src/FinanceApp.McpServer/skills/   MCP-hosted skill content
  monthly-summary/SKILL.md         (skill-md type, live-computed summary-<year>-<month> resource)
  goals-progress/SKILL.md          (skill-md type, live SavingsGoalRepository data)
  emergency-fund/SKILL.md + references/{how-much,where-to-keep-it}.md          (archive type)
  debt-payoff-strategies/SKILL.md + references/{avalanche,snowball}.md         (archive type)

docs/
  spec.md                                    Full technical specification (source of truth)
  diagram_chatsession_approval_flow.md       Detailed mermaid doc for the tool-approval sub-flow
  AGUI_*.md, AGUI_FileMap/                   AG-UI / Blazor AI components: feature matrix, file map, lessons
  IssueNote_ChatPageCannotRestore.md         Why ChatPage cannot restore a saved chat, and the fix
```

## Getting started

**Prerequisites**: .NET 10 SDK, Docker (for Postgres and/or the full stack), and optionally a local Python 3
if you want `savings-calculator`'s scripts to actually execute. `SubprocessScriptRunner` picks the
interpreter by OS: `py` (the python.org launcher) on Windows, `python3` everywhere else. The
`FinanceApp.Web` Docker image already installs `python3`. On Windows, install Python from python.org, not the
Microsoft Store. The Store's `python3` alias is a stub that exits with code 9009. Outbound internet access is
needed for the `exchange-rates` skill (Frankfurter API).

1. Copy `.env.example` to `.env` and fill in values:

   | Variable | Purpose |
   |---|---|
   | `POSTGRES_DB` / `POSTGRES_USER` / `POSTGRES_PASSWORD` | Postgres container credentials |
   | `AI__ENGINE_TYPE` | `Azure` \| `OpenAI` \| `Ollama` \| `Gemini` \| `Anthropic` |
   | `AI__ENDPOINT` / `AI__MODEL_NAME` / `AI__API_KEY` | Provider connection details |
   | `AI__SUPPORTS_VISION` | Enables the receipt-OCR skill's multimodal path |
   | `MCP_BASE_URL` | Where `FinanceApp.Web` reaches the standing MCP server |
   | `MCP_SIGNING_KEY` | Shared signing key for the short-lived per-session JWT the Web app mints |
   | `AUTO_MIGRATE` | Gate for `FinanceApp.Web` running `Database.MigrateAsync()` on startup |
   | `AGUI_SIGNING_KEY` | Signing key (at least 32 characters) for the 5-minute token the AG-UI pages use to call `/agui/*`. Compose passes it to `web` as `AgUi__SigningKey`. Required for the AG-UI pages outside Development (prod compose stops if unset); `dotnet run` locally can use env var `AgUi__SigningKey` or the Development random key |
   | `AGUI_LOG_MODEL_INPUT` | `true` logs what is sent to the model on the AG-UI pages (debug only) |

2. **Local dev inner loop** (McpServer is a standing service — start it first, it's no longer spawned as
   a per-session subprocess):

   ```bash
   docker compose up postgres -d
   dotnet run --project src/FinanceApp.McpServer   # standing HTTP service
   
   $env:AgUi__LogModelInput = "true"
   dotnet run --project src/FinanceApp.Web         # auto-migrates DB, connects to McpServer over HTTP
   dotnet watch --project src/FinanceApp.Web       # hot reload variant
   ```
   view mcp skill from server
   ```bash
   # Start MCP Inspector
   npx @modelcontextprotocol/inspector

   # Open Another terminal get mcp Authorization header
   dotnet test tests/FinanceApp.McpServer.Tests --filter ManualDevTokenTool --logger "console;verbosity=detailed"
   ```

3. **Full stack via Docker Compose** (`postgres` + `mcpserver` + `web`; `ollama` is commented out by
   default, assuming a host-installed Ollama reachable via `host.docker.internal`):

   ```bash
   docker compose up --build
   ```

4. **Tests** (whole suite, no Docker/Postgres/LLM needed — see [Testing](#testing)):

   ```bash
   dotnet test
   ```

5. **EF Core migrations** (`FinanceApp.Web` is the design-time startup project, not `Core`):

   ```bash
   dotnet ef migrations add <Name> --project src/FinanceApp.Core --startup-project src/FinanceApp.Web
   ```

## How a chat turn flows: UI → ChatSessionService → skill execution

Every chat turn goes through the same pipeline regardless of which skill eventually fires. This is the
combined view; see [`docs/diagram_chatsession_approval_flow.md`](docs/diagram_chatsession_approval_flow.md)
for a more detailed treatment of just the tool-approval sub-flow.

```mermaid
sequenceDiagram
    actor User
    participant UI as Chat.razor
    participant CSS as ChatSessionService
    participant AF as AgentFactory
    participant Agent as AIAgent (HarnessAgent)
    participant Skill as Skill execution<br/>(class-based / inline / file-based / MCP)
    participant Log as SkillActivityExtractor<br/>+ AgentActivityLog.razor

    User->>UI: types a message, clicks Send
    UI->>CSS: SendAsync(message)
    alt first turn on this circuit
        CSS->>CSS: GetOrCreateAgentAsync()<br/>AgentSkillsProviderBuilder: UseSkill + UseFileSkill x2<br/>+ UseSource(dynamic inline) + [UseMcpSkills if reachable]
        CSS->>AF: CreateAgent(chatClient, skillsProvider)
        AF->>Agent: chatClient.AsHarnessAgent(HarnessAgentOptions)
    end
    CSS->>Agent: RunStreamingAsync(message, session)
    loop streamed updates
        Agent-->>CSS: AgentRunResponseUpdate (may contain FunctionCallContent:<br/>load_skill / read_skill_resource / run_skill_script)
        CSS-->>UI: forward update
        UI->>Log: SkillActivityExtractor.Extract(update)
        Log-->>UI: render activity chip
        alt run_skill_script AND not auto-approved
            Agent-->>UI: ToolApprovalRequestContent (stream ends)
            UI->>User: show Approve / Reject card
            User->>UI: clicks Approve/Reject
            UI->>CSS: ResumeWithApprovalAsync(response)
            CSS->>Agent: RunStreamingAsync(ToolApprovalResponseContent, session)
        end
        Agent->>Skill: execute matched skill (see per-type diagrams below)
        Skill-->>Agent: result
    end
    Agent-->>UI: final assistant message (rendered via Markdig)
```

Two-tier approval: `load_skill` and `read_skill_resource` are **never** gated
(`DisableLoadSkillApproval`/`DisableReadSkillResourceApproval` = `true`); only `run_skill_script` reaches
`SkillActionClassifier.Classify` → `SkillApprovalPolicy.IsAutoApproved`, keyed on the user's
`AutoApproveWrites` / `AutoApproveExecuteScript` flags on `ApplicationUser`.

### Per-skill-type branches

**Class-based — Budgeting** (in-process, no approval-affecting I/O beyond the DB):

```mermaid
sequenceDiagram
    participant Agent as AIAgent
    participant Skill as BudgetSkill
    participant DB as FinanceDbContext (via FixedCurrentUserAccessor)
    Agent->>Skill: run_skill_script (e.g. add_transaction, check_budget_status)
    Skill->>DB: BudgetRepository query/write, scoped to captured userId
    DB-->>Skill: result
    Skill-->>Agent: script result
```

**Class-based — Exchange rates** (no per-user data, so no `FixedCurrentUserAccessor`; resolves a fresh
`IExchangeRateService` per call so `IHttpClientFactory` handler rotation still applies):

```mermaid
sequenceDiagram
    participant Agent as AIAgent
    participant Skill as ExchangeRateSkill
    participant Svc as IExchangeRateService<br/>(FrankfurterExchangeRateService)
    participant API as api.frankfurter.dev
    Agent->>Skill: run_skill_script (get_exchange_rate / convert_amount)
    Skill->>Svc: GetRateAsync(from, to)
    Svc->>API: GET latest rate
    API-->>Svc: rate (or failure -> null)
    Svc-->>Skill: decimal? rate
    Skill-->>Agent: "1 USD = 36.xxxx THB" / "$100.00 = ฿3,6xx.xx" (or a plain error, never a guessed number)
```

**Inline — Receipt OCR** (skill is registered *mid-session*, before or during a chat, not at agent build
time):

```mermaid
sequenceDiagram
    actor User
    participant Upload as ReceiptUpload.razor
    participant CSS as ChatSessionService
    participant Skill as ReceiptOcrSkillFactory (per upload)
    participant LLM as IChatClient (vision)
    User->>Upload: uploads a receipt image
    Upload->>CSS: RegisterReceiptSkill(receiptId)
    CSS->>CSS: add AgentInlineSkill to DynamicInlineSkillsSource<br/>(.DisableCaching() re-discovers skills every turn)
    Note over CSS: no rebuild of the agent/session — existing chat history preserved
    Upload->>CSS: SendAsync("Extract with AI")
    CSS->>Skill: run_skill_script extract_receipt
    Skill->>LLM: GetResponseAsync(image + prompt)
    LLM-->>Skill: extracted fields (vendor, amount, category...)
    Skill-->>CSS: writes Transaction, marks Receipt Succeeded/Failed
```

**File-based — Savings goals + calculator** (two cooperating skills: guidance-only `savings-goals`,
script-backed `savings-calculator`):

```mermaid
sequenceDiagram
    participant Agent as AIAgent
    participant FS as AgentFileSkillsSource (skills/)
    participant Runner as SubprocessScriptRunner
    participant Py as python3 subprocess
    Agent->>FS: load_skill("savings-goals" or "savings-calculator")
    FS-->>Agent: SKILL.md content
    Agent->>FS: read_skill_resource(references/*.md)
    FS-->>Agent: reference content
    Agent->>Runner: run_skill_script(project-savings.py / project-debt-payoff.py, args)
    Runner->>Py: Process.Start(python3, script, args)
    Py-->>Runner: stdout (exact math result)
    Runner-->>Agent: script result
```

**MCP-based — Monthly summary, goals progress, emergency fund, debt payoff** (standing HTTP service,
never trusts an LLM-supplied user id):

```mermaid
sequenceDiagram
    participant CSS as ChatSessionService
    participant Issuer as McpAccessTokenIssuer
    participant Launcher as McpServerLauncher
    participant MCP as FinanceApp.McpServer (HTTP)
    participant Reg as McpSkillRegistry
    participant Handler as IMcpSkillResourceHandler
    CSS->>Issuer: mint short-lived JWT for this session's user
    CSS->>Launcher: TryStartAsync (HttpClientTransport + bearer token)
    alt server reachable & token valid
        Launcher-->>CSS: McpClient ready -> .UseMcpSkills(client)
        Note over CSS: user resolved server-side from the JWT<br/>(HttpUserContextAccessor) — never from an LLM argument
        CSS->>MCP: load_skill / read_skill_resource (resources/read)
        MCP->>Reg: dispatch by CanHandle
        Reg->>Handler: ReadResourceAsync (e.g. summary-<year>-<month>, goals current, archive zip)
        Handler-->>MCP: resource content
        MCP-->>CSS: result
    else unreachable or 401
        Launcher-->>CSS: null (logged warning)
        Note over CSS: .UseMcpSkills(...) is skipped entirely — graceful degradation,<br/>chat continues with the other 3 skill sources
    end
```

### Adding an MCP `skill-md` skill or resource

A `skill-md` skill on `FinanceApp.McpServer` is one `IMcpSkillResourceHandler` class serving two kinds of
content: its `SKILL.md` (static guidance) and any number of **resources** (static text, or JSON computed
live from Postgres on every read). `McpSkillRegistry` routes each `resources/read` to the first handler
whose `CanHandle(uri)` returns true.

**How a resource name becomes a URI.** The skill root is the index entry's `url` minus `SKILL.md`, and the
framework appends the `resourceName` the model asked for:

```
read_skill_resource("monthly-summary", "summary-2026-09")  ->  skill://monthly-summary/summary-2026-09
read_skill_resource("goals-progress", "current")           ->  skill://goals-progress/current
```

The model learns resource names **only from `SKILL.md`**. The framework reads `skill://index.json`, then
the skill's `SKILL.md`, then whatever resource the model asks for. It never asks the server to list a skill's
resources. A resource that `SKILL.md` doesn't mention will never be called.

**Every resource this server serves** (MCP endpoint `http://localhost:5299/`, `app.MapMcp()` at the root,
bearer JWT required):

| URI | Served by | Returns |
|---|---|---|
| `skill://index.json` | `McpSkillRegistry` | every handler's `IndexEntry`, merged |
| `skill://monthly-summary/SKILL.md` | `MonthlySummaryResourceHandlers` | static guidance |
| `skill://monthly-summary/summary-<year>-<month>` (e.g. `summary-2026-09`) | same, `BuildSummaryJsonAsync` | live JSON for that month |
| `skill://goals-progress/SKILL.md` | `GoalsProgressResourceHandlers` | static guidance |
| `skill://goals-progress/current` | same, `BuildGoalsJsonAsync` | live JSON for every goal |
| `skill://emergency-fund/archive.zip` | `ArchiveSkillResourceHandler` | base64 zip of `SKILL.md` + `references/` |
| `skill://debt-payoff-strategies/archive.zip` | same | base64 zip of `SKILL.md` + `references/` |

**Calling a resource by hand.** The easiest way is MCP Inspector (see [Getting started](#getting-started)).
Connect with transport *Streamable HTTP* to `http://localhost:5299/`, add the header
`Authorization: Bearer <token>` from `ManualDevTokenTool`, then open *Resources* and read a URI. Or use
plain `curl`. The server is stateless, so one POST per read works without an `initialize` handshake:

```bash
curl -s http://localhost:5299/ \
  -H "Authorization: Bearer <token>" \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"skill://monthly-summary/summary-2026-09"}}'
```

The reply is a single SSE `event: message` whose `data:` is the JSON-RPC result. Tested against a running
server:
- `index.json`, `SKILL.md`, and `archive.zip` reads return content.
- A malformed name (`summary-aug`) returns the handler's "Expected 'summary-<year>-<month>'" message.
- No token returns `401`.
- Live resources need Postgres. Without it they fail with a generic `"An error occurred."`
- `ManualDevTokenTool` mints a token for a *random* userId, so live resources return empty data unless
  that user has rows.

**Fixed vs. parameterized resource** — the two existing live resources are the two patterns to copy:

| | `goals-progress` → `current` | `monthly-summary` → `summary-<year>-<month>` |
|---|---|---|
| Resource name | one fixed name | carries its argument (the month) in the name |
| `CanHandle` | exact match: `uri is SkillMdUri or CurrentUri` | prefix match: `uri.StartsWith("skill://monthly-summary/")` |
| Dispatch order | any | check `SkillMdUri` **before** the prefix branch, or `SKILL.md` falls into the summary parser |
| Parsing | none | `TryParsePeriod`. On failure it throws `McpException` naming the expected format, and that text reaches the model so it can retry |
| Which user | `ICurrentUserAccessor.UserId` (from the JWT) | same. Never from the resource name |
| Computation | `SavingsGoalRepository.GetGoalsProgressAsync` (Core) | `MonthlySummaryRepository.GetMonthlySummaryAsync` (Core), which reuses `BudgetRepository.GetBudgetStatusAsync` so Near/Over matches the budgeting skill |
| Output | JSON whose fields `SKILL.md` documents | JSON whose fields `SKILL.md` documents |

**Checklist.**
- *New resource on an existing skill*: add its URI to `CanHandle`, add a case to `ReadResourceAsync`, and
  describe the `resourceName` in that skill's `SKILL.md`. No change to `Program.cs`, `McpSkillRegistry`, or
  `FinanceApp.Web`.
- *New `skill-md` skill*:
  1. Write `src/FinanceApp.McpServer/skills/<name>/SKILL.md`, naming its resources.
  2. Add a handler class implementing `IMcpSkillResourceHandler`. Copy `GoalsProgressResourceHandlers`:
     `IndexEntry` with `type = "skill-md"`, `ListableResources` = `SKILL.md` only, `CanHandle`, and
     `ReadResourceAsync`.
  3. Register it in `Program.cs` with `AddScoped<IMcpSkillResourceHandler, YourHandler>()`.
  4. Add a handler test like `GoalsProgressResourceHandlersTests` (EF Core InMemory).
- *Limits*:
  - Resources are read-only and take no structured arguments. Encode inputs in the name, like
    `summary-2026-09`. Anything that needs real parameters or writes belongs in a class-based skill (`[AgentSkillScript]`).
  - `archive` skills are different: their resources are static files inside the zip, extracted on the Web
    side, with no per-resource handler code.

### Key files to jump to

| Step | File | Key members |
|---|---|---|
| UI entry | `src/FinanceApp.Web/Components/Pages/Chat.razor` | `SendAsync`, `DrainAsync`, `RespondToApprovalAsync` |
| Session/agent orchestration | `src/FinanceApp.Web/Services/ChatSessionService.cs` | `SendAsync`/`SendAsyncCore`, `ResumeWithApprovalAsync`, `GetOrCreateAgentAsync`, `RegisterReceiptSkill` |
| Agent construction | `src/FinanceApp.AI/AgentFactory.cs` | `AgentFactory.CreateAgent` |
| Approval policy + activity extraction | `src/FinanceApp.AI/SkillActivity.cs` | `SkillActionClassifier`, `SkillApprovalPolicy`, `SkillActivityExtractor` |
| Activity log UI | `src/FinanceApp.Web/Components/Pages/AgentActivityLog.razor` | renders `List<SkillActivityEntry>` |
| Class-based skill | `src/FinanceApp.Skills/Budgeting/BudgetSkill.cs` | `add_transaction`, `top_up_funds`, `list_transactions`, `list_categories`, `set_budget`, `transfer_budget`, `check_budget_status`, `contribute_to_goal` |
| Class-based skill (2nd) | `src/FinanceApp.Skills/ExchangeRates/ExchangeRateSkill.cs` | `get_exchange_rate`, `convert_amount` |
| Exchange-rate backend | `src/FinanceApp.Web/Services/ExchangeRates/FrankfurterExchangeRateService.cs` | `GetRateAsync` |
| Inline skill | `src/FinanceApp.Skills/ReceiptOcr/ReceiptOcrSkillFactory.cs` | `Create`, script `extract_receipt`, resource `receipt_status` |
| File-based skill runner | `src/FinanceApp.Skills/SubprocessScriptRunner.cs` | `RunAsync` |
| MCP token issuance / client | `src/FinanceApp.Web/Services/McpAccessTokenIssuer.cs`, `McpServerLauncher.cs` | `TryStartAsync` |
| MCP server registry | `src/FinanceApp.McpServer/McpSkillRegistry.cs` | aggregates every `IMcpSkillResourceHandler` |

## AG-UI chat (Microsoft.AspNetCore.Components.AI)

Besides the in-process `Chat.razor` above, the app has a second chat built on the experimental **Blazor AI
components** (`Microsoft.AspNetCore.Components.AI`, prerelease for all of .NET 11) and the **AG-UI**
protocol. It reuses the same skills and the same per-user isolation. The old chat stays for comparison.

**Two layers**

| Layer | Package | Role |
|---|---|---|
| Blazor AI components | `Microsoft.AspNetCore.Components.AI` | UI: `ChatPage`, `MessageList`, `MessageInput`, `UIAgent<TState>`, content blocks (`FunctionApprovalBlock`, `UIActionBlock`, rich text) |
| AG-UI client / server | `AGUI.Client`, `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore` | SSE event stream between the page and the agent: text, tool calls, approvals, shared state (`STATE_SNAPSHOT` / `STATE_DELTA`) |

**Pages** (menu *AGUI Chat*, all require sign-in)

| Route | What it shows |
|---|---|
| `/agui-chat-plain` | `ChatPage` with defaults only |
| `/agui-chat` | Full chat: tool chips, Approve / Reject card, skill cards (progress, line chart), markdown |
| `/agui-chat-advance` | The above plus a Transactions panel (frontend tools `set_filter` / `clear_filter`), a shared draft form (state snapshot) and a receipts review panel. Nothing is stored |
| `/agui-chat-advance-persistence` | Copy of `advance` that saves the chat in Postgres and restores messages and tool chips when the page is reopened. Has a *New chat* button |
| `/agui-draft`, `/agui-checklist` | Pilots: shared form + frontend actions, and a monthly checklist (snapshot + delta) |
| `/agui-diagnostics` | Shows the user the server resolved for the token |

**How a request is secured.** The page mints a 5-minute JWT (`AgUiAccessTokenIssuer`) and calls
`/agui/*` (`MapGroup("/agui").RequireAuthorization(...)` in `AgUiEndpoints.cs`). `AgentRequestContext`
resolves the user from the validated token on every request, never from an argument the model or the
browser supplies. The agent is shared, so every skill call reads the user per call, not at agent creation.

**Endpoints** (`src/FinanceApp.Web/Services/AgUi/AgUiEndpoints.cs`): `/agui/chat`, `/agui/chat-advance`,
`/agui/checklist`, `/agui/draft`, plus `/agui/health` and (development only) `/agui/whoami`.

**Saving and restoring a chat** (`/agui-chat-advance-persistence`). `ChatPage` hides its `AgentContext`, and
`AgentContext.RestoreAsync` adds turns silently, so a restore through `ChatPage` shows an empty screen. The
page therefore owns the context, restores it **before the first draw**, and renders `MessageList` +
`MessageInput` itself. Storage is two tables, `ChatConversations` and `ConversationUpdates`, scoped per user
by an EF query filter; the update JSON is a `text` column, not `jsonb`, because `jsonb` reorders keys and
breaks the `$type` discriminator. A finished exchange is written only when the chat is Idle (dropped on
error), and an answered approval is replayed without calling the model. Details and limits:
[`docs/IssueNote_ChatPageCannotRestore.md`](docs/IssueNote_ChatPageCannotRestore.md). Apply the migration
(`AUTO_MIGRATE`) before opening the page.

**Known limits.** Everything here is experimental. Evidence comes from one model (Qwen3.5-9B) and
scripted fake-model tests, and the persistence page has not been checked on screen against a real model. A
frontend tool that is declared on the client silences server-side approval, so the Transactions filter is
used only where no approval is needed (see the feature matrix).

## Testing

`dotnet test` at the repo root runs everything — the whole suite is **Docker/Postgres/LLM-free**.

**Class-based (`BudgetSkill`)** — `tests/FinanceApp.Skills.Tests`
- `BudgetSkillTests` calls `[AgentSkillScript]` methods directly as plain async calls (no LLM), including
  explicit cross-user isolation tests.
- `BudgetAllocationSummaryTests`, `BudgetStatusTests`, `MonthlySummaryRepositoryTests`,
  `SavingsGoalRepositoryTests` cover the underlying repositories.
- Infra: EF Core InMemory, `FixedCurrentUserAccessor`. No Docker.

**Class-based (`ExchangeRateSkill`) + multi-currency** — `tests/FinanceApp.Skills.Tests`, `tests/FinanceApp.Web.Tests`
- `ExchangeRateSkillTests` drives `get_exchange_rate`/`convert_amount` against `FakeExchangeRateService`,
  including the "couldn't fetch" error path.
- `CurrencyFormatterTests` covers symbols/formatting for every supported currency.
- `FrankfurterExchangeRateServiceTests` (`FinanceApp.Web.Tests`) tests the real HTTP service against a fake
  `HttpMessageHandler`, so it needs no network.

**Inline (`ReceiptOcrSkillFactory`)** — `tests/FinanceApp.Skills.Tests/ReceiptOcrSkillFactoryTests.cs`
- Scripted `FakeChatClient`/`ThrowingChatClient` doubles cover category matching, vendor-history override,
  missing-amount and chat-client-failure paths, and the `receipt_status` resource.
- **Gap**: the actual multimodal OCR call against a real vision-capable provider is not exercised here —
  manual verification needed once a real provider is configured.

**File-based (`savings-goals` + `savings-calculator`)** — `tests/FinanceApp.AI.Tests/FileSkillTests.cs` +
`tests/FinanceApp.Skills.Tests/SubprocessScriptRunnerTests.cs`
- `FileSkillTests` runs a real round trip against the actual `skills/` directory content
  (`load_skill`/`read_skill_resource`) using a scripted `IChatClient`, but stops short of
  `run_skill_script`.
- `SubprocessScriptRunnerTests` covers argument-handling/error paths, real script discovery, and the
  OS-based interpreter choice (`py` on Windows, `python3` elsewhere). It also runs `project-savings.py` for
  real when that interpreter is on `PATH`, and skips that case otherwise.
- **Gap**: `project-debt-payoff.py` has no real-execution test, and no test runs a script through a live LLM
  calling `run_skill_script`.

**MCP-based (`monthly-summary`, `goals-progress`, `emergency-fund`, `debt-payoff-strategies`)** —
`tests/FinanceApp.McpServer.Tests`
- Handler-level tests (`MonthlySummaryResourceHandlersTests`, `GoalsProgressResourceHandlersTests`,
  `ArchiveSkillResourceHandlerTests`, `McpSkillRegistryTests`) run against EF Core InMemory.
- `McpServerConcurrentIsolationTests` uses a real `WebApplicationFactory<Program>` to prove per-request
  JWT-scoped user isolation — the property handler-level tests alone can't structurally prove.
- `McpServerProcessTests` spawns the real server as a subprocess and talks to it over real HTTP with a real
  `McpClient`, including three explicit 401 cases (missing / invalid / expired token).
- `AgentMcpSkillsSourceTests` builds the client the same way `ChatSessionService` does
  (`.UseMcpSkills(...)`) and runs one agent turn against a fake model over the real JwtBearer pipeline.
  This proves the framework's own archive-download path handles the base64 wire quirk: both archive skills
  are downloaded, decoded, and extracted.
- `McpSkillsExtractionDirectoryTests` (`FinanceApp.Web.Tests`) covers the per-session extraction directory
  and its cleanup. `McpResourceReadLoggingTests` / `SkillCallLoggingTests` cover the skill-call logs.
- **Gap**: no live Postgres here, so reading a real `summary-<year>-<month>` resource end-to-end is
  untested.

## Example prompts

Type these into the chat UI — the same request works in Thai or English; both are shown for reference.

| Feature | Thai | English |
|---|---|---|
| Budgeting | เดือนนี้ฉันกินข้าวนอกบ้านไปเท่าไหร่แล้ว | How much have I spent on Dining this month? |
| Budgeting | เดือนนี้ซื้อของเข้าบ้านไปเท่าไหร่แล้ว | How much have I spent on Groceries this month? |
| Budgeting | วันนี้กินข้าวกลางวันที่ร้าน 120 บาท บันทึกให้หน่อย (ลงหมวด Dining) | Record a 120 THB lunch at a restaurant (goes to Dining) |
| Budgeting | ซื้อของที่ซุปเปอร์ 850 บาท บันทึกให้หน่อย (ลงหมวด Groceries) | I bought 850 THB of groceries at the supermarket, please record it (goes to Groceries) |
| Budgeting | ช่วยโอนงบจากหมวด Entertainment ไปหมวด Groceries 500 บาท | Transfer 500 THB of budget from Entertainment to Groceries |
| Budgeting | วันนี้ได้เงินเดือน 30,000 บาท บันทึกให้หน่อย | I got my 30,000 THB salary today, please record it |
| Budgeting | ตั้งงบหมวด Dining เดือนนี้ 4,000 บาท | Set my Dining budget to 4,000 THB for this month |
| Budgeting | ขอดูรายการใช้จ่ายสัปดาห์นี้ | Show my transactions from this week |
| Budgeting | โอนเงินเข้าเป้าหมาย Car 2,000 บาท | Put 2,000 THB toward my Car goal |
| Exchange rates | ตอนนี้ 1 USD เท่ากับกี่บาท | What's the USD to THB exchange rate right now? |
| Exchange rates | 100 ยูโรเป็นเงินบาทเท่าไหร่ | Convert 100 EUR to THB |
| Exchange rates + Budgeting | ค่าอาหาร 50 USD เป็นเงินบาทเท่าไหร่ และยังอยู่ในงบหมวด Dining ไหม | A 50 USD dinner is how much in THB, and does it still fit my Dining budget? |
| Receipt OCR | ช่วยอ่านใบเสร็จนี้ให้หน่อย แล้วบันทึกเป็นรายการให้ด้วย | Please read this receipt and record it as a transaction |
| Savings goals | ถ้าฉันเก็บเดือนละ 5,000 บาท จะถึงเป้าหมาย 100,000 บาทเมื่อไหร่ | If I save 5,000 THB a month, when will I reach my 100,000 THB goal? |
| Savings goals | แนะนำวิธีจัดสรรเงินเดือนแบบ 50/30/20 ให้หน่อย | Explain the 50/30/20 budgeting rule for allocating my income |
| Savings goals | ถ้าออมเดือนละ 5,000 บาท ถึง 1,000,000 บาท เทียบดอกเบี้ย 0% กับ 5% กับ 10% ต่างกันกี่เดือน | Compare 5,000 THB a month to reach 5,000,000  THB at 0% 5% 15%. |
| Monthly summary | สรุปการเงินเดือนนี้ให้หน่อย พร้อมคำแนะนำ | Summarize this month's finances with advice |
| Goals progress | เป้าหมายการออมของฉันตอนนี้ไปถึงไหนแล้ว | How is my savings goal progress looking right now? |
| Emergency fund | ฉันควรมีเงินสำรองฉุกเฉินเท่าไหร่ และควรเก็บไว้ที่ไหน | How much emergency fund should I have, and where should I keep it? |
| Debt payoff | ฉันควรใช้วิธี snowball หรือ avalanche ในการโปะหนี้ | Should I use the snowball or avalanche method to pay off debt? |

Food categories: **Groceries** is food bought to cook at home, **Dining** is eating out for any meal
(breakfast, lunch or dinner, not only dinner). There is no `Food`, `Breakfast` or `Lunch` category. Category
names are matched case-insensitively, and the model can call `list_categories` to see the stored names.

## Status

Implementation status is tracked in detail in [`AGENTS.md`](AGENTS.md) and
[`docs/spec.md`](docs/spec.md) — both are kept current as work lands. Headline gaps, carried forward
deliberately rather than silently:

- **Not verified in this environment**: the actual chat loop through a real LLM (no Ollama/Postgres
  available here — only framework mechanics via scripted `IChatClient` tests, plus real subprocess-over-
  HTTP tests for the MCP server, are confirmed), and a real vision-capable provider call for receipt OCR.
  The `savings-calculator` scripts do run for real on this dev machine via `py`, but only from the
  test suite, not from a live model calling `run_skill_script`.
- **Deliberately deferred future work**: OAuth 2.1 support so `FinanceApp.McpServer` can also serve
  external clients (ChatGPT/Claude Desktop) directly, and a possible `HarnessAgent`-based monthly-report
  enhancement.
