# LocalSqlAgent (V1 — Read-Only)

Privacy-first, local-LLM assistant for Microsoft SQL Server (T-SQL). Runs completely on `127.0.0.1` using **Ollama** + **.NET 10** + **Microsoft.SqlServer.TransactSql.ScriptDom**.

## Why it stays private
- **Zero row data leaves your database to the LLM:** only table/column/FK metadata goes into the local Ollama prompt. Results go straight from SQL Server to your local browser grid.
- **Loopback locked in code:** `LoopbackGuard` rejects non-loopback URLs for both Ollama and the web UI when `EnforceLoopbackOnly` is `true`.
- **Zero external CDNs:** the web UI uses local HTML/CSS/JS only.
- **No row data in audit logs:** `logs/audit.jsonl` records metadata (timestamp, prompt, SQL, pass/fail, row count, timing), never query result rows.

## Architecture
- `src/SqlAgent.Core` — config (`GovernanceOptions`, `OllamaOptions`, `SemanticHints`), contracts, `LoopbackGuard`
- `src/SqlAgent.Schema` — `sys.*` SQL Server introspector, local cache, keyword+FK `SchemaRetriever`, governance filter
- `src/SqlAgent.Llm` — loopback-only `OllamaClient` + T-SQL prompt builder (tuned for 3B–7B CPU models)
- `src/SqlAgent.Security` — `TSqlAstValidator` (`ScriptDom TSql170Parser`): single statement, SELECT/CTE only in `ReadOnly` (and explicit `INSERT`/`UPDATE`/`DELETE` with mandatory `WHERE` in `DmlConfirm`), no `INTO`/`OUTPUT ... INTO`, no DDL/`MERGE`/`TRUNCATE`/`EXEC`/`xp_`/`sp_`/`OPENROWSET`, no cross-DB/linked servers, unbound-alias detection, table/write-table & sensitive-column blocklists (including `SELECT *` protection), AST-level `MaskedColumns` lineage (prevents alias bypass & cross-table false positives), and schema-aware invalid-column hints with privacy-safe FK join paths
- `src/SqlAgent.Execution` — `Microsoft.Data.SqlClient` runner with timeout, `MaxRows` cap, AST-index masking, V2 `DmlSqlExecutor` (`BEGIN TRAN` dry-run preview + always-rollback + single-use SHA-256 approval token + row-count drift abort), and JSONL audit log
- `src/SqlAgent.Web` — ASP.NET Core Minimal API + offline web UI on `http://127.0.0.1:5055`
- `db/seed/` — `SqlAgentLab` schema, realistic synthetic data (with ties, NULLs, orphan customers, and synthetic sensitive columns), and a `db_datareader` login template
- `tests/SqlAgent.Tests` — ScriptDom security/bypass tests & core logic tests
- `tools/SqlAgent.Benchmark` — reproducible 15-question `SqlAgentLab` eval comparing models on exact result match, AST@1, retries, and warm CPU latency

## Benchmark Results (Ryzen 7 5700U, 16 GB RAM, CPU-only)

15-question suite against `SqlAgentLab` comparing before vs. after V1 polish (deterministic schema prefix for Ollama KV-cache reuse, `keep_alive: 15m`, anti-join/FK guidance, schema-aware AST column hints, retry temperature bump to `0.25`):

| Model | Run | Exact Match | Exec OK | AST@1 | Retries | Avg Latency | Median Latency |
|---|---|---:|---:|---:|---:|---:|---:|
| `qwen2.5-coder:7b` | Baseline | 15/15 | 15/15 | 15/15 | 0 | 51.9 s | 62.8 s |
| `qwen2.5-coder:7b` | **Polished V1** | **14/15*** | **15/15** | 14/15 | 1 | **15.1 s** | **11.8 s** |
| `qwen2.5-coder:3b` | Baseline | 13/15 | 14/15 | 14/15 | 3 | 16.3 s | 15.3 s |
| `qwen2.5-coder:3b` | **Polished V1** | **13/15** | 13/15 | 13/15 | 5 | **10.6 s** | **8.0 s** |

*\*`qwen2.5-coder:7b`'s lone diff (`monthly_revenue_2026`) executed cleanly with exact right numbers and one extra `OrderYear` column. **Recommendation:** use `qwen2.5-coder:7b` as default — **5.3× faster median latency** after KV-cache prefix polish with 15/15 execution.*

Re-run the benchmark anytime:
```powershell
dotnet run --project tools\SqlAgent.Benchmark -- qwen2.5-coder:3b,qwen2.5-coder:7b
```

## Quick Start

### 1. Create the test database (`SqlAgentLab`)
```powershell
sqlcmd -S localhost -E -i db\seed\01_schema.sql
sqlcmd -S localhost -E -i db\seed\02_seed.sql
```
*(Optional least-privilege login: edit password in `db\seed\03_readonly_user.sql`, run it, and update `ConnectionStrings:SqlServer` in `src\SqlAgent.Web\appsettings.json`.)*

### 2. Run tests
```powershell
dotnet test
```

### 3. Start the local web UI
```powershell
dotnet run --project src\SqlAgent.Web
```
Open **http://127.0.0.1:5055** in your browser.

## Enabling Sensitive Column Governance
Edit `config/governance.json` (see `config/governance.example-restricted.json` for a ready-to-copy sample):
- Add entries to `BlockedColumns` (e.g. `"dbo.Employees.Salary"`).
- Blocked columns are **hidden from the LLM prompt** AND **rejected by ScriptDom** (direct reference, alias reference, CTE reference, or `SELECT *` / `t.*`).
- Add entries to `MaskedColumns` if you want returned values replaced with `***REDACTED***`.

## V2 Controlled DML Mode (`DmlConfirm`)
`config/governance.json` defaults to **`ReadOnly`**. To opt into V2:
1. Copy `config/governance.example-dml.json` into `config/governance.json` (and optionally create a least-privilege writer login using `db/seed/04_dml_writer_user.sql` and set `ConnectionStrings:SqlServerWrite`).
2. `INSERT`/`UPDATE`/`DELETE` **never auto-commit**: every request executes inside `BEGIN TRAN`, captures exact `AffectedRows` plus optional before/after sample rows, and **always rolls back**.
3. Clicking **Approve & Commit** sends a single-use SHA-256 approval token (`POST /api/dml/commit`), re-validates the AST, and aborts/rolls back automatically if `rowsAffected` drifts from the preview count or exceeds `MaxAffectedRows`.

Run live SQL Server V2 integration tests against `SqlAgentLab`:
```powershell
$env:SQLAGENT_LIVE_DB="1"; dotnet test --filter FullyQualifiedName~LiveSqlServerV2Tests
```

## Roadmap
- **V1 (complete & hardened):** Read-only SELECT/CTE assistant, AST guardrails, AST-lineage masking, unbound-alias checks, on-demand `/api/explain`, follow-up refinement toggle, local audit log, offline UI
- **V2 (implemented & tested):** Controlled DML mode (`AgentMode.DmlConfirm`) with transactional dry-run preview (`ROLLBACK`), write-table policies, single-use SHA-256 approval gate, and optimistic row-count drift protection
- **V3 (planned):** Promoted parameterized query templates, decoupled `SqlAgent.Application` host, scoped app API keys, local MCP server, and VS Code extension
