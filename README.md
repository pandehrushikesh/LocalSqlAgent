# LocalSqlAgent (V1 Read-Only & V2 Controlled DML)

Privacy-first, local-LLM assistant for Microsoft SQL Server (T-SQL). Runs completely on `127.0.0.1` using **Ollama** + **.NET 10** + **Microsoft.SqlServer.TransactSql.ScriptDom (`TSql170Parser`)**.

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

## Architecture
- `src/SqlAgent.Core` — config (`GovernanceOptions`, `DmlOptions`, `OllamaOptions`, `SemanticHints`), contracts, `LoopbackGuard`
- `src/SqlAgent.Schema` — `sys.*` SQL Server introspector, local cache, keyword+FK `SchemaRetriever`, governance filter
- `src/SqlAgent.Llm` — loopback-only `OllamaClient` + T-SQL prompt builder (V1/V2 system prompts, explain prompt, follow-up refinement, `<think>` stripping)
- `src/SqlAgent.Security` — `TSqlAstValidator` (`ScriptDom TSql170Parser`), AST masking lineage analyzer, and DML `PreviewSelectSql` builder
- `src/SqlAgent.Execution` — `SqlQueryExecutor` (timeout, `MaxRows`, AST-index masking), `DmlSqlExecutor` + `InMemoryDmlPreviewStore`, and `JsonlAuditLogger`
- `src/SqlAgent.Web` — ASP.NET Core Minimal API (string enum JSON serialization) + offline web UI on `http://127.0.0.1:5055`
- `db/seed/` — `SqlAgentLab` schema, realistic synthetic data (ties, NULLs, orphan customers, out-of-order `PaymentDate`/`PaymentId`, synthetic sensitive columns), `03_readonly_user.sql`, and `04_dml_writer_user.sql`
- `tests/SqlAgent.Tests` — unit tests (V1 security, AST masking, alias scoping, V2 DML guardrails, approval store) + opt-in live SQL Server 2025 V2 integration test (`LiveSqlServerV2Tests`)
- `tools/SqlAgent.Benchmark` — reproducible `SqlAgentLab` eval suite comparing local models on exact result match, AST@1, retries, and warm CPU latency (currently 16 questions, including `last_payment_amount`)

## API Endpoints (Localhost Only)
| Method | Endpoint | Purpose |
|---|---|---|
| `GET` | `/api/status` | Mode, loopback/governance counts, DB & Ollama health, installed local models |
| `GET` | `/api/schema?refresh=false` | Governance-filtered database schema metadata |
| `POST` | `/api/ask` | Generate (and optionally execute or dry-run) T-SQL from plain English; supports follow-up refinement |
| `POST` | `/api/run-sql` | Validate and execute (or dry-run) manual T-SQL from the editor |
| `POST` | `/api/explain` | On-demand plain-English explanation of a T-SQL query (SQL text only, no row data) |
| `POST` | `/api/dml/commit` | Commit a pending V2 DML dry-run using a single-use SHA-256 approval token |
| `POST` | `/api/dml/cancel` | Discard a pending V2 DML dry-run token |
| `GET` | `/api/audit?limit=40` | Recent local audit entries (metadata only, no row data) |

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
# Offline unit tests (58 tests)
dotnet test

# Opt-in live SQL Server V2 integration test against SqlAgentLab (cleans up its own test row)
$env:SQLAGENT_LIVE_DB="1"; dotnet test --filter FullyQualifiedName~LiveSqlServerV2Tests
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

## Roadmap
- **V1 (complete & hardened):** Read-only `SELECT`/CTE assistant, ScriptDom `TSql170` guardrails, AST-lineage masking, unbound-alias checks, on-demand `/api/explain`, follow-up refinement toggle, latest-row query guidance, local audit log, offline UI
- **V2 (implemented & verified live):** Controlled DML mode (`AgentMode.DmlConfirm`) with transactional dry-run preview (`ROLLBACK`), Before/After grids, write-table policies, single-use SHA-256 approval gate, and optimistic row-count drift protection
- **V3 (planned):** Promoted parameterized query templates (design-time LLM, deterministic runtime API with zero LLM on the hot path), decoupled `SqlAgent.Application` library, scoped per-client API keys, local MCP server, and VS Code extension
