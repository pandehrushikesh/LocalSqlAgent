# LocalSqlAgent (V1 Read-Only · V2 Controlled DML · V3 Data Provider)

Privacy-first, local-LLM assistant and governed data provider for Microsoft SQL Server (T-SQL). Runs completely on `127.0.0.1` by default using **Ollama** + **.NET 10** + **Microsoft.SqlServer.TransactSql.ScriptDom (`TSql170Parser`)**.

## Why it stays private
- **Zero row data leaves your database to the LLM:** only table/column/FK metadata (and SQL text for `/api/explain`) goes into the local Ollama prompt. Query results go straight from SQL Server to your local browser grid.
- **Loopback locked in code:** `LoopbackGuard` rejects non-loopback URLs for both Ollama and the web UI when `EnforceLoopbackOnly` is `true`.
- **Zero external CDNs:** the web UI uses local HTML/CSS/JS only.
- **No row data in audit logs:** `logs/audit.jsonl` records metadata (timestamp, action, statement kind, prompt, SQL, pass/fail, row count, timing), never query result rows.

## Features

### V1 — Hardened Read-Only Mode (`AgentMode.ReadOnly`, default)
- **T-SQL AST validation (`ScriptDom TSql170Parser`):** single statement only; `SELECT`/CTEs only; blocks `INTO`, DML, DDL, `EXEC`, `xp_*`, `sp_*`, `OPENROWSET`, cross-DB queries, and linked servers.
- **Unbound-alias detection:** matches real SQL Server alias scoping (rejects out-of-scope aliases like CTE aliases referenced in the outer query) and returns schema-aware invalid-column hints with privacy-safe FK join paths.
- **AST-level `MaskedColumns` lineage:** computes exact 0-based output column indices across aliases (`PersonalEmail AS x`), expressions (`UPPER(...)`), CTEs, derived tables, `UNION` branches, and `SELECT *` expansions — preventing both alias bypass and cross-table false positives.
- **On-demand `Explain SQL` (`/api/explain`):** plain-English breakdown of the generated T-SQL syntax (no row data sent).
- **Follow-up refinement toggle:** pass the previous question and SQL as context while preserving Ollama's static KV-cache prompt prefix.
- **T-SQL semantic guardrails:** explicit guidance for `DISTINCT`, `DENSE_RANK()` ("2nd/Nth highest"), `ROW_NUMBER()` ("top N per group"), `LEFT JOIN ... IS NULL` (anti-joins), and `TOP (1) ORDER BY <date_col> DESC, <pk_col> DESC` for "last / latest / most recent" rows (avoiding `MAX(Amount)` shortcuts).

### V2 — Controlled DML Mode (`AgentMode.DmlConfirm`, opt-in)
- **Safe write-only allowlist:** permits `SELECT` (no `INTO`), `INSERT`, `UPDATE`, and `DELETE` only. Still blocks `DDL` (`CREATE`/`ALTER`/`DROP`/`TRUNCATE`), `MERGE`, `EXEC`, `WAITFOR`, `OUTPUT ... INTO`, cross-DB queries, and linked servers.
- **Hard write guardrails:** mandatory `WHERE` clause on `UPDATE`/`DELETE` (`RequireWhereClause`), per-table write allow/block lists (`AllowedWriteTables`/`BlockedWriteTables`, including aliased targets), sensitive-column write blocking (`BlockedColumns`), and `MaxAffectedRows` cap.
- **Two-step transactional dry-run preview:** DML **never auto-commits**. Every `INSERT`/`UPDATE`/`DELETE` executes inside `BEGIN TRAN`, captures exact `AffectedRows` plus optional **Before / After** sample rows (excluding `BlockedColumns` and redacting `MaskedColumns`), and **always rolls back**.
- **Zero-trust approval gate:** clicking **Approve & Commit** sends a single-use, expiring, SHA-256-verified token (`POST /api/dml/commit`), re-validates the AST, and automatically **aborts and rolls back** if `rowsAffected` drifts from the dry-run count (`ROW_COUNT_DRIFT`) or exceeds `MaxAffectedRows`.
- **Optional separate write login:** keep `ConnectionStrings:SqlServer` on a `db_datareader` account and set `ConnectionStrings:SqlServerWrite` to a least-privilege writer login.

### V3 — Governed Application Data Provider (Zero-LLM Runtime API)
- **Design-time LLM, deterministic runtime:** promote validated V1 `SELECT` queries into versioned JSON templates under `templates/{id}.v{version}.json` (Git-friendly, SHA-256 verified on load and execution).
- **Strict Read-Only enforcement:** `TemplateSecurityValidator` always validates templates against a `ReadOnly` governance clone — even when the local operator has V2 `DmlConfirm` enabled.
- **SQL-injection-proof parameters:** ScriptDom detects `@param` references; runtime binds strictly typed `SqlParameter`s (`String`, `Int`, `BigInt`, `Decimal`, `Bool`, `Date`, `DateTime`, `Guid`) with `MinValue`/`MaxValue`/`MaxLength` checks and optional per-template in-memory caching.
- **LAN App Mode (opt-in, fail-closed):** setting `V3:ExposureMode = "LanAppOnly"` (see `config/v3.example-lan.json`) exposes **ONLY** `/api/v3/health` and authorized `/api/v3/templates/*` read/execute endpoints to non-loopback clients — with mandatory SHA-256 hashed `X-Api-Key` auth (constant-time comparison), HTTPS enforcement (unless explicitly bypassed behind a TLS reverse proxy), and per-client rate limiting (`429 Too Many Requests` + `Retry-After`). All LLM, DML, schema, audit, promote, delete, and UI endpoints remain strictly loopback-only (`403 Forbidden` remotely).
- **Shared host architecture:** `SqlAgent.Application` and `SqlAgent.Templates` are pure libraries reusable by future MCP servers, VS Code extensions, or desktop apps.

### Phase 3D — Local MCP Server (`src/SqlAgent.Mcp`)
Zero-dependency JSON-RPC 2.0 **stdio MCP server** so AI tools and editors (VS Code Copilot/MCP, Claude Desktop, Cursor, Antigravity) can safely query your SQL Server **without ever holding DB credentials**:
- **Tools exposed:** `list_tables`, `describe_table` (governance-filtered), `list_templates`, `run_template` (preferred zero-LLM path), `ask_select` (**always locked to `ReadOnly`** even when operator UI is in `DmlConfirm`), `explain_sql`, and opt-in `preview_dml` (only in `DmlConfirm`, **always rolls back**, omits approval token — `commit_dml` is never exposed to autonomous MCP clients).
- **Build & register** (see `config/mcp.example.json`):
  ```powershell
  dotnet build src\SqlAgent.Mcp
  ```
  ```json
  {
    "mcpServers": {
      "local-sql-agent": {
        "command": "dotnet",
        "args": [
          "run", "--project", "C:\\Users\\Prachi\\source\\repos\\LocalSqlAgent\\src\\SqlAgent.Mcp\\SqlAgent.Mcp.csproj",
          "--no-build", "--", "--root", "C:\\Users\\Prachi\\source\\repos\\LocalSqlAgent"
        ]
      }
    }
  }
  ```

## Where V3 Sits (Side-by-Side Comparison)

V3 sits right at the **Repository / Read Data-Access boundary** — replacing hard-coded read queries compiled inside each application with a centralized, versioned, governed HTTP data layer.

```text
Traditional:
  UI → Controller → Business Logic → Repository (EF Core, compiled C#) → SQL Server

With V3 (for an app that has business logic):
  UI → Controller → Business Logic → HTTP call to V3 Template API → SQL Server

With V3 (for simple dashboards / reports / internal tools):
  Dashboard / Script → HTTP call to V3 Template API → SQL Server
  (no Controller, no EF Core, no Repository boilerplate needed)
```

### What Happens When the Database Changes?

| Change | Traditional (Controller + EF Core) | With V3 |
|---|---|---|
| **DB structure changes** (e.g. `Orders` split into 2 tables, or column `OrderDate` renamed to `PlacedAt`) | Update Entity class → DbContext → Repository query → **recompile & redeploy API** | Regenerate the query in LocalSqlAgent (LLM reads the new schema), alias output columns to match (`AS OrderDate`), promote **`v2`**, click Reload. **App code doesn't even recompile.** |
| **Query logic changes** (e.g. "exclude `Refunded` orders from revenue too, not just `Cancelled`") | Edit C# LINQ query → rebuild → redeploy API | Promote a new template version (`monthly_revenue.v2.json`), commit the JSON diff in Git, reload. **Zero app redeploy.** |
| **New report/query needed** (e.g. "top 5 customers this quarter") | Add DTO → Repository method → Service method → Controller endpoint → deploy | Ask LocalSqlAgent → verify results → **Promote to V3** → instant `POST /api/v3/templates/.../execute`. |
| **Output shape changes** (e.g. UI wants a brand-new field displayed) | Update API + UI | Still update UI (and Business Logic if it inspects that field). V3 isolates the *DB/SQL*, not the UI. |

*Rule of thumb:* keep **EF Core / Repository** for your core domain model, complex writes, and transactional business workflows; use **V3** as the shared, governed **read / reporting data provider** (version-controlled, API-wrapped queries with centralized masking, caching, rate limiting, and no DB credentials inside client apps).

## Architecture
- `src/SqlAgent.Mcp` — zero-dependency stdio MCP JSON-RPC 2.0 server (`list_tables`, `describe_table`, `list_templates`, `run_template`, `ask_select`, `explain_sql`, dry-run-only `preview_dml`; never exposes `commit_dml`)
- `src/SqlAgent.Application` — reusable `SqlAgentOrchestrator` shared across hosts (web UI, MCP server, future VS Code/desktop)
- `src/SqlAgent.Templates` — versioned JSON `FileTemplateRegistry`, `TemplateSecurityValidator` (SHA-256 + ReadOnly AST + drift checks + typed param binding), and cached `ParameterizedTemplateExecutor`
- `src/SqlAgent.Core` — config (`GovernanceOptions`, `DmlOptions`, `V3Options`, `OllamaOptions`, `SemanticHints`), contracts, `LoopbackGuard`
- `src/SqlAgent.Schema` — `sys.*` SQL Server introspector, local cache, keyword+FK `SchemaRetriever`, governance filter
- `src/SqlAgent.Llm` — loopback-only `OllamaClient` + T-SQL prompt builder (V1/V2 system prompts, explain prompt, follow-up refinement, `<think>` stripping)
- `src/SqlAgent.Security` — `TSqlAstValidator` (`ScriptDom TSql170Parser`), AST masking lineage analyzer, and DML `PreviewSelectSql` builder
- `src/SqlAgent.Execution` — `SqlQueryExecutor` (timeout, `MaxRows`, AST-index masking), `DmlSqlExecutor` + `InMemoryDmlPreviewStore`, and `JsonlAuditLogger`
- `src/SqlAgent.Web` — ASP.NET Core Minimal API (`V3AccessMiddleware` + string enum JSON serialization) + offline web UI on `http://127.0.0.1:5055`
- `templates/` — Git-friendly versioned V3 JSON templates (`last_payment.v1.json`, `monthly_revenue.v1.json`)
- `db/seed/` — `SqlAgentLab` schema, realistic synthetic data (ties, NULLs, orphan customers, out-of-order `PaymentDate`/`PaymentId`, synthetic sensitive columns), `03_readonly_user.sql`, and `04_dml_writer_user.sql`
- `tests/SqlAgent.Tests` — unit tests (V1/V2/V3 security, AST masking, templates, tamper detection) + opt-in live SQL Server 2025 V2/V3 integration tests
- `tools/SqlAgent.Benchmark` — reproducible `SqlAgentLab` eval suite comparing local models on exact result match, AST@1, retries, and warm CPU latency (currently 16 questions, including `last_payment_amount`)

## API Endpoints
| Method | Endpoint | Access | Purpose |
|---|---|---|---|
| `GET` | `/api/status` | Loopback only | Mode, loopback/governance/V3 counts, DB & Ollama health, installed models |
| `GET` | `/api/schema?refresh=false` | Loopback only | Governance-filtered database schema metadata |
| `POST` | `/api/ask` | Loopback only | Generate (and execute or dry-run) T-SQL from plain English; supports refinement |
| `POST` | `/api/run-sql` | Loopback only | Validate and execute (or dry-run) manual T-SQL from the editor |
| `POST` | `/api/explain` | Loopback only | On-demand plain-English explanation of T-SQL (SQL text only, no row data) |
| `POST` | `/api/dml/commit` | Loopback only | Commit a pending V2 DML dry-run using a single-use SHA-256 approval token |
| `POST` | `/api/dml/cancel` | Loopback only | Discard a pending V2 DML dry-run token |
| `GET` | `/api/audit?limit=40` | Loopback only | Recent local audit entries (metadata only, no row data) |
| `GET` | `/api/v3/health` | Loopback / LAN | Safe health probe (status, exposure mode, template counts) |
| `GET` | `/api/v3/templates` | Loopback / LAN (Key) | List authorized templates (SQL hidden for remote clients) |
| `POST` | `/api/v3/templates/{id}/execute` | Loopback / LAN (Key + Rate Limit) | Deterministically execute latest valid template version |
| `POST` | `/api/v3/templates/{id}/v{version}/execute` | Loopback / LAN (Key + Rate Limit) | Deterministically execute a pinned template version |
| `POST` | `/api/v3/templates/inspect-params` | Loopback only | Detect `@param` placeholders via ScriptDom |
| `POST` | `/api/v3/templates/promote` | Loopback only | Promote validated read-only T-SQL into next template version |
| `POST` | `/api/v3/templates/reload` | Loopback only | Reload `templates/` from disk and re-run SHA-256/AST/drift checks |
| `DELETE` | `/api/v3/templates/{id}?version=n` | Loopback only | Remove a template version and clear its cache |

## Benchmark Results (Ryzen 7 5700U, 16 GB RAM, CPU-only)

Historical 15-question suite against `SqlAgentLab` comparing before vs. after V1 polish (deterministic schema prefix for Ollama KV-cache reuse, `keep_alive: 15m`, anti-join/FK guidance, schema-aware AST column hints, retry temperature bump to `0.25`):

| Model | Run | Exact Match | Exec OK | AST@1 | Retries | Avg Latency | Median Latency |
|---|---|---:|---:|---:|---:|---:|---:|
| `qwen2.5-coder:7b` | Baseline | 15/15 | 15/15 | 15/15 | 0 | 51.9 s | 62.8 s |
| `qwen2.5-coder:7b` | **Polished V1** | **14/15*** | **15/15** | 14/15 | 1 | **15.1 s** | **11.8 s** |
| `qwen2.5-coder:3b` | Baseline | 13/15 | 14/15 | 14/15 | 3 | 16.3 s | 15.3 s |
| `qwen2.5-coder:3b` | **Polished V1** | **13/15** | 13/15 | 13/15 | 5 | **10.6 s** | **8.0 s** |

*\*`qwen2.5-coder:7b`'s lone diff (`monthly_revenue_2026`) executed cleanly with exact right numbers and one extra `OrderYear` column. **RAM tip on 16 GB laptops:** use `qwen2.5-coder:7b` when ~7–8+ GB RAM is free (best accuracy, **5.3× faster median latency** with KV cache); switch to `qwen3:4b` or `qwen2.5-coder:3b` in the UI dropdown when RAM is tighter (~5–6 GB free) to avoid page-file swapping/timeouts.*

Re-run the benchmark anytime (now includes `last_payment_amount` as question #16):
```powershell
dotnet run --project tools\SqlAgent.Benchmark -- qwen2.5-coder:3b,qwen3:4b,qwen2.5-coder:7b
```

## Quick Start

### 1. Create the test database (`SqlAgentLab`)
```powershell
sqlcmd -S localhost -E -i db\seed\01_schema.sql
sqlcmd -S localhost -E -i db\seed\02_seed.sql
```
*(Optional least-privilege logins: edit passwords in `db\seed\03_readonly_user.sql` and `db\seed\04_dml_writer_user.sql`, run them, and configure `ConnectionStrings:SqlServer` and `ConnectionStrings:SqlServerWrite` in `src\SqlAgent.Web\appsettings.json`.)*

### 2. Run tests
```powershell
# Offline unit tests (65 tests)
dotnet test

# Opt-in live SQL Server V2 & V3 integration tests against SqlAgentLab
$env:SQLAGENT_LIVE_DB="1"; dotnet test --filter "FullyQualifiedName~LiveSqlServerV2Tests|FullyQualifiedName~LiveV3TemplateExecution"
Remove-Item Env:SQLAGENT_LIVE_DB
```

### 3. Start the local web UI (V1 Read-Only default)
```powershell
dotnet run --project src\SqlAgent.Web
```
Open **http://127.0.0.1:5055** in your browser.

## Enabling Sensitive Column Governance (V1 & V2)
Edit `config/governance.json` (see `config/governance.example-restricted.json` for a ready-to-copy sample):
- Add entries to `BlockedColumns` (e.g. `"dbo.Employees.Salary"`).
- Blocked columns are **hidden from the LLM prompt**, **rejected by ScriptDom** (direct reference, alias reference, CTE reference, `SELECT *` / `t.*`, and DML `INSERT`/`UPDATE` writes), and **excluded from V2 dry-run previews**.
- Add entries to `MaskedColumns` if you want returned values replaced with `***REDACTED***` via AST-computed output column indices (safe against aliasing, expressions, CTEs, and cross-table same-name columns).

## Enabling V2 Controlled DML Mode (`DmlConfirm`)
`config/governance.json` defaults to **`ReadOnly`**. To opt into V2 locally:
```powershell
Copy-Item config\governance.json config\governance.backup.json
Copy-Item config\governance.example-dml.json config\governance.json
dotnet run --project src\SqlAgent.Web
```
- The top badge switches to **`MODE: DML (CONFIRM)`**.
- Any `INSERT`/`UPDATE`/`DELETE` executes inside `BEGIN TRAN`, displays an amber **dry-run (rolled back)** card with exact affected row count and optional **Before / After** sample rows, and requires clicking **Approve & Commit** (or **Discard**).
- To revert to V1 Read-Only:
  ```powershell
  Copy-Item config\governance.backup.json config\governance.json -Force
  Remove-Item config\governance.backup.json
  ```

## Enabling V3 LAN App Mode (Optional)
Default `V3:ExposureMode` is **`LoopbackOnly`**. To expose **only** read-only promoted templates to external/LAN apps:
1. Generate a strong API key and compute its SHA-256 hex hash in PowerShell (never store the plaintext key in config):
   ```powershell
   $key = [Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Max 256 }))
   $hash = ([BitConverter]::ToString([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))) -replace '-','').ToLowerInvariant()
   Write-Host "KEY (give to client): $key"
   Write-Host "SHA256 (put in config): $hash"
   ```
2. Merge `config/v3.example-lan.json` into your local config with your TLS URL (`https://...`), `ClientId`, `ApiKeySha256`, `RateLimitPerMinute`, and `AllowedTemplates`.
3. External clients call:
   ```powershell
   Invoke-RestMethod -Method Post -Uri "https://<host>:5443/api/v3/templates/monthly_revenue/execute" `
     -Headers @{ "X-Api-Key" = $key } -ContentType "application/json" `
     -Body '{"parameters":{"Year":2026}}'
   ```
   Ollama remains locked to `127.0.0.1`, and `/api/ask`, `/api/dml/*`, `/api/audit`, `/api/schema`, and the UI return `403 Forbidden` to non-loopback callers.

## Roadmap
- **V1 (complete & hardened):** Read-only `SELECT`/CTE assistant, ScriptDom `TSql170` guardrails, AST-lineage masking, unbound-alias checks, on-demand `/api/explain`, follow-up refinement toggle, latest-row query guidance, local audit log, offline UI
- **V2 (implemented & verified live):** Controlled DML mode (`AgentMode.DmlConfirm`) with transactional dry-run preview (`ROLLBACK`), Before/After grids, write-table policies, single-use SHA-256 approval gate, and optimistic row-count drift protection
- **V3 (Phases 3A–3C implemented & verified):** Shared `SqlAgent.Application`, versioned JSON `SqlAgent.Templates` registry with SHA-256/AST/drift checks, typed parameterized executor with caching, LAN app mode with mandatory SHA-256 API keys & rate limiting, UI Promote flow & Templates tab
- **V3 Phase 3D (MCP server implemented & tested):** Zero-dependency stdio MCP server (`src/SqlAgent.Mcp`) with governance-filtered tools and no autonomous DML commit; VS Code extension planned next
