const SAMPLE_PROMPTS = [
  "List all distinct cities where customers are located, sorted alphabetically.",
  "Find the 2nd highest employee salary using DENSE_RANK.",
  "Show the top 5 customers by total order revenue (excluding cancelled orders).",
  "List customers who have never placed any order.",
  "Show the most expensive product in each category.",
  "List all unpaid or overdue invoices with customer name and due date.",
  "Show each employee along with their manager's name.",
  "Monthly order count and total revenue for 2026."
];

const state = {
  schema: null,
  pinnedTables: new Set(),
  lastResult: null,
  busy: false
};

const el = (id) => document.getElementById(id);

async function init() {
  bindEvents();
  renderSamples();
  await Promise.all([loadStatus(), loadSchema(false)]);
}

function bindEvents() {
  document.querySelectorAll(".tab").forEach((btn) => {
    btn.addEventListener("click", () => switchTab(btn.dataset.tab));
  });

  el("askRunBtn").addEventListener("click", () => askAgent(true));
  el("generateOnlyBtn").addEventListener("click", () => askAgent(false));
  el("runManualSqlBtn").addEventListener("click", runManualSql);
  el("copySqlBtn").addEventListener("click", copySql);
  el("exportCsvBtn").addEventListener("click", exportCsv);
  el("refreshSchemaBtn").addEventListener("click", () => loadSchema(true));
  el("refreshAuditBtn").addEventListener("click", loadAudit);
  el("schemaSearch").addEventListener("input", renderSchema);

  el("questionInput").addEventListener("keydown", (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
      askAgent(true);
    }
  });
}

function switchTab(name) {
  document.querySelectorAll(".tab").forEach((t) => {
    t.classList.toggle("active", t.dataset.tab === name);
  });
  el("queryTab").classList.toggle("active", name === "query");
  el("historyTab").classList.toggle("active", name === "history");
  if (name === "history") {
    loadAudit();
  }
}

function renderSamples() {
  const container = el("samplePrompts");
  container.innerHTML = "";
  SAMPLE_PROMPTS.forEach((prompt) => {
    const btn = document.createElement("button");
    btn.className = "sample-btn";
    btn.textContent = prompt;
    btn.addEventListener("click", () => {
      el("questionInput").value = prompt;
      switchTab("query");
      el("questionInput").focus();
    });
    container.appendChild(btn);
  });
}

async function loadStatus() {
  try {
    const res = await fetch("/api/status");
    const data = await res.json();

    el("modeBadge").textContent = `MODE: ${data.mode.toUpperCase()}`;
    el("loopbackBadge").textContent = data.loopbackOnly ? "127.0.0.1 ONLY" : "NETWORK ALLOWED";
    el("loopbackBadge").className = `badge ${data.loopbackOnly ? "badge-safe" : "badge-warn"}`;
    el("govBadge").textContent = `Blocked: ${data.blockedTablesCount}T / ${data.blockedColumnsCount}C`;

    const dbBadge = el("dbBadge");
    if (data.databaseConnected) {
      dbBadge.textContent = `DB: ${data.databaseName} (${data.visibleTableCount} tables)`;
      dbBadge.className = "badge badge-safe";
    } else {
      dbBadge.textContent = "DB: offline";
      dbBadge.className = "badge badge-danger";
      dbBadge.title = data.databaseError || "Cannot connect to SQL Server";
    }

    const llmBadge = el("ollamaBadge");
    if (data.ollamaConnected) {
      llmBadge.textContent = `LLM: ${data.availableModels.length} local model(s)`;
      llmBadge.className = "badge badge-safe";
    } else {
      llmBadge.textContent = "LLM: offline";
      llmBadge.className = "badge badge-danger";
      llmBadge.title = data.ollamaError || "Cannot reach Ollama on localhost";
    }

    const select = el("modelSelect");
    select.innerHTML = "";
    const models = data.availableModels.length > 0 ? data.availableModels : [data.defaultModel];
    models.forEach((m) => {
      const opt = document.createElement("option");
      opt.value = m;
      opt.textContent = m;
      if (m === data.defaultModel) opt.selected = true;
      select.appendChild(opt);
    });
  } catch (err) {
    el("ollamaBadge").textContent = "Status error";
    el("ollamaBadge").className = "badge badge-danger";
  }
}

async function loadSchema(refresh) {
  try {
    const res = await fetch(`/api/schema?refresh=${refresh ? "true" : "false"}`);
    if (!res.ok) {
      const detail = await res.text();
      el("schemaList").innerHTML = `<p class="hint-text">Could not load schema yet. Run db/seed scripts on SQL Server first.</p>`;
      el("schemaList").title = detail;
      return;
    }
    state.schema = await res.json();
    renderSchema();
  } catch (err) {
    el("schemaList").innerHTML = `<p class="hint-text">Schema unavailable.</p>`;
  }
}

function renderSchema() {
  const list = el("schemaList");
  list.innerHTML = "";
  if (!state.schema || !state.schema.tables) return;

  const filter = el("schemaSearch").value.trim().toLowerCase();
  const tables = state.schema.tables.filter((t) => {
    if (!filter) return true;
    const full = `${t.schema}.${t.name}`.toLowerCase();
    return full.includes(filter) || t.columns.some((c) => c.name.toLowerCase().includes(filter));
  });

  tables.forEach((t) => {
    const fullName = `${t.schema}.${t.name}`;
    const details = document.createElement("details");
    details.className = "schema-table";
    if (filter) details.open = true;

    const summary = document.createElement("summary");
    const left = document.createElement("span");
    left.className = "schema-table-left";

    const cb = document.createElement("input");
    cb.type = "checkbox";
    cb.checked = state.pinnedTables.has(fullName);
    cb.title = "Pin this table into the LLM prompt";
    cb.addEventListener("click", (e) => e.stopPropagation());
    cb.addEventListener("change", () => {
      if (cb.checked) state.pinnedTables.add(fullName);
      else state.pinnedTables.delete(fullName);
      updatePinnedInfo();
    });

    const label = document.createElement("span");
    label.textContent = fullName;
    left.append(cb, label);

    const rows = document.createElement("span");
    rows.className = "row-hint";
    rows.textContent = `${t.estimatedRowCount}r`;

    summary.append(left, rows);
    details.appendChild(summary);

    const ul = document.createElement("ul");
    ul.className = "schema-cols";
    t.columns.forEach((c) => {
      const li = document.createElement("li");
      const nameSpan = document.createElement("span");
      nameSpan.textContent = c.isPrimaryKey ? `${c.name} (PK)` : c.name;
      const typeSpan = document.createElement("span");
      typeSpan.className = "col-type";
      typeSpan.textContent = c.dataType;
      li.append(nameSpan, typeSpan);
      ul.appendChild(li);
    });
    details.appendChild(ul);
    list.appendChild(details);
  });

  updatePinnedInfo();
}

function updatePinnedInfo() {
  if (state.pinnedTables.size === 0) {
    el("pinnedInfo").textContent = "Auto-selecting relevant tables";
  } else {
    el("pinnedInfo").textContent = `Pinned: ${Array.from(state.pinnedTables).join(", ")}`;
  }
}

function setBusy(busy, message) {
  state.busy = busy;
  el("askRunBtn").disabled = busy;
  el("generateOnlyBtn").disabled = busy;
  el("runManualSqlBtn").disabled = busy;
  el("askRunBtn").textContent = busy ? (message || "Working…") : "Generate & Run";
}

function showError(msg) {
  const banner = el("errorBanner");
  if (!msg) {
    banner.classList.add("hidden");
    banner.textContent = "";
  } else {
    banner.textContent = msg;
    banner.classList.remove("hidden");
  }
}

async function askAgent(execute) {
  const question = el("questionInput").value.trim();
  if (!question || state.busy) return;

  showError("");
  setBusy(true, "Thinking locally…");

  try {
    const res = await fetch("/api/ask", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        question,
        execute,
        modelOverride: el("modelSelect").value || null,
        includeTables: state.pinnedTables.size > 0 ? Array.from(state.pinnedTables) : null
      })
    });

    const data = await res.json();
    if (!res.ok) {
      showError(data.detail || data.error || "Request failed.");
      return;
    }
    renderResponse(data);
  } catch (err) {
    showError(`Network error: ${err.message}`);
  } finally {
    setBusy(false);
  }
}

async function runManualSql() {
  const sql = el("sqlEditor").value.trim();
  if (!sql || state.busy) return;

  showError("");
  setBusy(true, "Validating…");

  try {
    const res = await fetch("/api/run-sql", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sql })
    });
    const data = await res.json();
    if (!res.ok) {
      showError(data.detail || data.error || "Manual SQL failed.");
      return;
    }
    renderResponse(data);
  } catch (err) {
    showError(`Network error: ${err.message}`);
  } finally {
    setBusy(false);
  }
}

function renderResponse(data) {
  el("sqlEditor").value = data.finalSql || "";
  el("metaTiming").textContent = `${data.totalElapsedMs} ms`;
  el("metaTables").textContent = data.selectedTables?.length ? `Tables: ${data.selectedTables.join(", ")}` : "";
  el("metaRetries").textContent = data.retryCount > 0 ? `Retries: ${data.retryCount}` : "";

  const summary = el("validationSummary");
  summary.innerHTML = "";
  (data.passedChecks || []).forEach((chk) => {
    const pill = document.createElement("span");
    pill.className = "check-pill check-pass";
    pill.textContent = `✓ ${chk}`;
    summary.appendChild(pill);
  });
  (data.validationErrors || []).forEach((err) => {
    const pill = document.createElement("span");
    pill.className = "check-pill check-fail";
    pill.textContent = `✕ ${err}`;
    summary.appendChild(pill);
  });
  if (data.executionError) {
    const pill = document.createElement("span");
    pill.className = "check-pill check-fail";
    pill.textContent = `SQL Error: ${data.executionError}`;
    summary.appendChild(pill);
  }

  const attemptsDetails = el("attemptsDetails");
  const attemptsBody = el("attemptsBody");
  attemptsBody.innerHTML = "";
  if (data.attempts && data.attempts.length > 1) {
    attemptsDetails.classList.remove("hidden");
    el("attemptsSummary").textContent = `View ${data.attempts.length} attempts (self-correction trace)`;
    data.attempts.forEach((a) => {
      const card = document.createElement("div");
      card.className = "attempt-card";
      const header = document.createElement("div");
      header.textContent = `Attempt ${a.attemptNumber} · ${a.llmElapsedMs} ms · ${a.validationPassed ? (a.executionError ? "SQL error" : "OK") : "Blocked"}`;
      card.appendChild(header);
      if (a.validationErrors?.length) {
        const e = document.createElement("div");
        e.style.color = "var(--danger)";
        e.textContent = a.validationErrors.join(" | ");
        card.appendChild(e);
      }
      if (a.executionError) {
        const e = document.createElement("div");
        e.style.color = "var(--danger)";
        e.textContent = a.executionError;
        card.appendChild(e);
      }
      const pre = document.createElement("pre");
      pre.textContent = a.sql;
      card.appendChild(pre);
      attemptsBody.appendChild(card);
    });
  } else {
    attemptsDetails.classList.add("hidden");
  }

  renderResults(data.result, data.validationPassed, data.executionError);
}

function renderResults(result, validationPassed, executionError) {
  const container = el("resultsContainer");
  const rowChip = el("rowCountChip");
  const truncChip = el("truncatedChip");
  const exportBtn = el("exportCsvBtn");
  state.lastResult = result || null;

  if (!validationPassed) {
    rowChip.textContent = "";
    truncChip.classList.add("hidden");
    exportBtn.classList.add("hidden");
    container.innerHTML = `<p class="empty-state">Blocked by ScriptDom governance validator. Review the errors above.</p>`;
    return;
  }

  if (executionError) {
    rowChip.textContent = "";
    truncChip.classList.add("hidden");
    exportBtn.classList.add("hidden");
    container.innerHTML = `<p class="empty-state">SQL Server returned an error. You can edit the query and click Validate &amp; Run SQL.</p>`;
    return;
  }

  if (!result) {
    rowChip.textContent = "";
    truncChip.classList.add("hidden");
    exportBtn.classList.add("hidden");
    container.innerHTML = `<p class="empty-state">SQL generated and validated (not executed yet). Click Validate &amp; Run SQL to execute.</p>`;
    return;
  }

  rowChip.textContent = `${result.rowCount} row(s) · ${result.elapsedMilliseconds} ms`;
  if (result.wasTruncated) {
    truncChip.textContent = "Truncated to MaxRows limit";
    truncChip.classList.remove("hidden");
  } else {
    truncChip.classList.add("hidden");
  }
  exportBtn.classList.toggle("hidden", result.rows.length === 0);

  if (result.rows.length === 0) {
    container.innerHTML = `<p class="empty-state">Query succeeded with 0 rows returned.</p>`;
    return;
  }

  const table = document.createElement("table");
  table.className = "grid";

  const thead = document.createElement("thead");
  const hr = document.createElement("tr");
  result.columns.forEach((col) => {
    const th = document.createElement("th");
    th.textContent = col;
    hr.appendChild(th);
  });
  thead.appendChild(hr);
  table.appendChild(thead);

  const tbody = document.createElement("tbody");
  result.rows.forEach((row) => {
    const tr = document.createElement("tr");
    row.forEach((val) => {
      const td = document.createElement("td");
      if (val === null || val === undefined) {
        td.textContent = "NULL";
        td.className = "null-cell";
      } else {
        td.textContent = String(val);
      }
      tr.appendChild(td);
    });
    tbody.appendChild(tr);
  });
  table.appendChild(tbody);

  container.innerHTML = "";
  container.appendChild(table);
}

async function copySql() {
  const sql = el("sqlEditor").value;
  if (!sql) return;
  await navigator.clipboard.writeText(sql);
  const btn = el("copySqlBtn");
  btn.textContent = "Copied!";
  setTimeout(() => { btn.textContent = "Copy SQL"; }, 1400);
}

function exportCsv() {
  const r = state.lastResult;
  if (!r || !r.rows.length) return;
  const esc = (v) => {
    if (v === null || v === undefined) return "";
    const s = String(v);
    return /[",\n]/.test(s) ? `"${s.replaceAll('"', '""')}"` : s;
  };
  const lines = [
    r.columns.map(esc).join(","),
    ...r.rows.map((row) => row.map(esc).join(","))
  ];
  const blob = new Blob([lines.join("\n")], { type: "text/csv;charset=utf-8;" });
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob);
  a.download = "localsqlagent-results.csv";
  a.click();
  URL.revokeObjectURL(a.href);
}

async function loadAudit() {
  const list = el("auditList");
  list.innerHTML = `<p class="empty-state">Loading…</p>`;
  try {
    const res = await fetch("/api/audit?limit=40");
    const entries = await res.json();
    if (!entries.length) {
      list.innerHTML = `<p class="empty-state">No queries logged yet.</p>`;
      return;
    }
    list.innerHTML = "";
    entries.forEach((e) => {
      const card = document.createElement("div");
      card.className = "audit-card";
      const top = document.createElement("div");
      top.className = "audit-top";
      const status = e.validationPassed ? (e.executionError ? "SQL error" : "PASS") : "BLOCKED";
      const leftSpan = document.createElement("span");
      leftSpan.textContent = `${new Date(e.timestampUtc).toLocaleString()} · ${e.model} · ${status}`;
      const rightSpan = document.createElement("span");
      rightSpan.textContent = `${e.rowCount ?? "-"} rows · ${e.elapsedMilliseconds ?? 0} ms`;
      top.append(leftSpan, rightSpan);
      const q = document.createElement("div");
      q.textContent = e.prompt || "";
      const pre = document.createElement("pre");
      pre.textContent = e.generatedSql || "";
      card.append(top, q, pre);
      list.appendChild(card);
    });
  } catch (err) {
    list.innerHTML = `<p class="empty-state">Could not load audit log.</p>`;
  }
}

init();
