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
- `src/SqlAgent.Security` — `TSqlAstValidator` (`ScriptDom TSql170Parser`): single statement, SELECT/CTE only, no `INTO`, no DML/DDL/`EXEC`/`xp_`/`sp_`/`OPENROWSET`, no cross-DB/linked servers, table & sensitive-column blocklists (including `SELECT *` protection)
- `src/SqlAgent.Execution` — `Microsoft.Data.SqlClient` runner with timeout, `MaxRows` cap, optional masking, and JSONL audit log
- `src/SqlAgent.Web` — ASP.NET Core Minimal API + offline web UI on `http://127.0.0.1:5055`
- `db/seed/` — `SqlAgentLab` schema, realistic synthetic data (with ties, NULLs, orphan customers, and synthetic sensitive columns), and a `db_datareader` login template
- `tests/SqlAgent.Tests` — ScriptDom security/bypass tests & core logic tests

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

## Roadmap
- **V1 (current):** Read-only SELECT/CTE assistant, AST guardrails, local audit log, offline UI
- **V2:** Controlled DML mode (`AgentMode.DmlConfirm`) with transactional dry-run preview (`ROLLBACK`) and explicit approval gate
- **V3:** Headless API / MCP server & promoted parameterized query templates
