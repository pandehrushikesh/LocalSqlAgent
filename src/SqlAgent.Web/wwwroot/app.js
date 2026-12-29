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
  lastQuestion: null,
  lastSql: null,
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
  el("promoteBtn").addEventListener("click", openPromotePanel);
  el("closePromoteBtn").addEventListener("click", () => el("promotePanel").classList.add("hidden"));
  el("detectParamsBtn").addEventListener("click", detectTemplateParams);
  el("saveTemplateBtn").addEventListener("click", savePromotedTemplate);
  el("reloadTemplatesBtn").addEventListener("click", reloadTemplates);
  el("explainSqlBtn").addEventListener("click", explainSql);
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
  el("templatesTab").classList.toggle("active", name === "templates");
  el("historyTab").classList.toggle("active", name === "history");
  if (name === "templates") {
    loadTemplates();
  } else if (name === "history") {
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

    const isDmlMode = String(data.mode || "").toLowerCase() === "dmlconfirm";
    const modeBadge = el("modeBadge");
    modeBadge.textContent = isDmlMode ? "MODE: DML (CONFIRM)" : `MODE: ${data.mode.toUpperCase()}`;
    modeBadge.className = `badge ${isDmlMode ? "badge-warn" : "badge-safe"}`;
    el("loopbackBadge").textContent = data.loopbackOnly ? "127.0.0.1 ONLY" : "NETWORK ALLOWED";
    el("loopbackBadge").className = `badge ${data.loopbackOnly ? "badge-safe" : "badge-warn"}`;
    el("govBadge").textContent = `Blocked: ${data.blockedTablesCount}T / ${data.blockedColumnsCount}C`;
    const v3Badge = el("v3Badge");
    if (v3Badge) {
      const invalidNote = data.v3InvalidTemplateCount > 0 ? ` (${data.v3InvalidTemplateCount} invalid)` : "";
      const exp = String(data.v3ExposureMode || "LoopbackOnly");
      v3Badge.textContent = `V3: ${data.v3TemplateCount || 0} tpl${invalidNote} · ${exp === "LanAppOnly" ? "LAN API" : "LOCAL"}`;
      v3Badge.className = `badge ${data.v3InvalidTemplateCount > 0 ? "badge-danger" : (exp === "LanAppOnly" ? "badge-warn" : "badge-neutral")}`;
    }
    const v3Chip = el("v3ModeChip");
    if (v3Chip) {
      v3Chip.textContent = `Exposure: ${data.v3ExposureMode || "LoopbackOnly"} · Clients: ${data.v3ClientCount || 0}`;
    }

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

  const refine = el("refineToggle").checked && state.lastSql;
  try {
    const res = await fetch("/api/ask", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        question,
        execute,
        modelOverride: el("modelSelect").value || null,
        includeTables: state.pinnedTables.size > 0 ? Array.from(state.pinnedTables) : null,
        previousQuestion: refine ? state.lastQuestion : null,
        previousSql: refine ? state.lastSql : null
      })
    });

    const data = await res.json();
    if (!res.ok) {
      showError(data.detail || data.error || "Request failed.");
      return;
    }
    state.lastQuestion = question;
    state.lastSql = data.finalSql || state.lastSql;
    el("refineWrap").classList.toggle("hidden", !state.lastSql);
    el("explainBox").classList.add("hidden");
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

  renderDmlPreview(data.dmlPreview);
  renderResults(data.result, data.validationPassed, data.executionError, Boolean(data.dmlPreview));
}

function renderDmlPreview(preview) {
  const panel = el("dmlPreviewPanel");
  panel.innerHTML = "";
  panel.className = "dml-preview-panel";

  if (!preview) {
    panel.classList.add("hidden");
    return;
  }

  if (preview.exceedsMaxRows) {
    panel.classList.add("dml-blocked");
  }

  const header = document.createElement("div");
  header.className = "dml-header";

  const titleWrap = document.createElement("div");
  titleWrap.className = "sql-title";
  const kindBadge = document.createElement("span");
  kindBadge.className = `badge ${preview.exceedsMaxRows ? "badge-danger" : "badge-warn"}`;
  kindBadge.textContent = `${formatStatementKind(preview.statementKind)} DRY-RUN (ROLLED BACK)`;
  const countChip = document.createElement("span");
  countChip.className = "meta-chip";
  countChip.textContent = `${preview.affectedRows} row(s) affected · target ${preview.targetTable || "unknown"} · ${preview.elapsedMilliseconds} ms`;
  titleWrap.append(kindBadge, countChip);

  const actions = document.createElement("div");
  actions.className = "btn-group";

  if (preview.token && !preview.exceedsMaxRows && preview.affectedRows > 0) {
    const commitBtn = document.createElement("button");
    commitBtn.className = "btn btn-warn";
    commitBtn.textContent = `Approve & Commit (${preview.affectedRows} row${preview.affectedRows === 1 ? "" : "s"})`;
    commitBtn.addEventListener("click", () => commitDml(preview, commitBtn, cancelBtn));

    const cancelBtn = document.createElement("button");
    cancelBtn.className = "btn btn-secondary";
    cancelBtn.textContent = "Discard";
    cancelBtn.addEventListener("click", () => cancelDml(preview.token, panel));
    actions.append(commitBtn, cancelBtn);
  }

  header.append(titleWrap, actions);
  panel.appendChild(header);

  const note = document.createElement("p");
  note.className = "dml-note";
  const expiryText = preview.expiresAtUtc ? ` Approval expires at ${new Date(preview.expiresAtUtc).toLocaleTimeString()}.` : "";
  note.textContent = `${preview.note || ""}${expiryText}`;
  panel.appendChild(note);

  if (preview.beforeRows || preview.afterRows) {
    const grids = document.createElement("div");
    grids.className = "dml-grids";
    if (preview.beforeRows) {
      grids.appendChild(buildPreviewGridBlock(`Before (${preview.beforeRows.rowCount} sample row(s))`, preview.beforeRows));
    }
    if (preview.afterRows) {
      grids.appendChild(buildPreviewGridBlock(`After dry-run (${preview.afterRows.rowCount} sample row(s))`, preview.afterRows));
    }
    panel.appendChild(grids);
  }

  panel.classList.remove("hidden");
}

function formatStatementKind(kind) {
  const names = { 0: "SELECT", 1: "INSERT", 2: "UPDATE", 3: "DELETE", 4: "OTHER" };
  if (typeof kind === "number") return names[kind] || "DML";
  return String(kind || "DML").toUpperCase();
}

function buildPreviewGridBlock(title, result) {
  const block = document.createElement("div");
  block.className = "dml-grid-block";
  const h3 = document.createElement("h3");
  h3.textContent = title;
  block.appendChild(h3);

  const wrap = document.createElement("div");
  wrap.className = "dml-table-wrap";
  if (!result.rows.length) {
    const p = document.createElement("p");
    p.className = "empty-state";
    p.style.padding = "8px 10px";
    p.textContent = "No matching sample rows.";
    wrap.appendChild(p);
  } else {
    wrap.appendChild(buildDataTable(result));
  }
  block.appendChild(wrap);
  return block;
}

async function commitDml(preview, commitBtn, cancelBtn) {
  const panel = el("dmlPreviewPanel");
  commitBtn.disabled = true;
  cancelBtn.disabled = true;
  commitBtn.textContent = "Committing…";

  try {
    const res = await fetch("/api/dml/commit", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ token: preview.token, sqlSha256: preview.sqlSha256 })
    });
    const data = await res.json();
    if (data.committed) {
      panel.className = "dml-preview-panel dml-committed";
      commitBtn.remove();
      cancelBtn.remove();
      const msg = document.createElement("p");
      msg.className = "dml-note";
      msg.textContent = `✓ ${data.message} (${data.elapsedMilliseconds} ms)`;
      panel.prepend(msg);
    } else {
      panel.className = "dml-preview-panel dml-blocked";
      commitBtn.remove();
      cancelBtn.remove();
      const msg = document.createElement("p");
      msg.className = "dml-note";
      msg.textContent = `✕ ${data.message}${data.error ? ` [${data.error}]` : ""}`;
      panel.prepend(msg);
    }
  } catch (err) {
    panel.className = "dml-preview-panel dml-blocked";
    commitBtn.disabled = false;
    cancelBtn.disabled = false;
    commitBtn.textContent = "Approve & Commit";
    showError(`Commit error: ${err.message}`);
  }
}

async function cancelDml(token, panel) {
  try {
    await fetch("/api/dml/cancel", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ token })
    });
  } finally {
    panel.innerHTML = `<p class="dml-note">Discarded pending DML change. Nothing was committed.</p>`;
    panel.className = "dml-preview-panel";
  }
}

function buildDataTable(result) {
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
  return table;
}

function renderResults(result, validationPassed, executionError, hasDmlPreview) {
  const container = el("resultsContainer");
  const rowChip = el("rowCountChip");
  const truncChip = el("truncatedChip");
  const exportBtn = el("exportCsvBtn");
  state.lastResult = result || null;

  if (hasDmlPreview) {
    rowChip.textContent = "";
    truncChip.classList.add("hidden");
    exportBtn.classList.add("hidden");
    container.innerHTML = "";
    return;
  }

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

  container.innerHTML = "";
  container.appendChild(buildDataTable(result));
}

async function explainSql() {
  const sql = el("sqlEditor").value.trim();
  if (!sql || state.busy) return;

  const box = el("explainBox");
  box.textContent = "Explaining SQL locally (no row data sent)…";
  box.classList.remove("hidden");
  el("explainSqlBtn").disabled = true;

  try {
    const res = await fetch("/api/explain", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        sql,
        modelOverride: el("modelSelect").value || null
      })
    });
    const data = await res.json();
    if (!res.ok) {
      box.textContent = data.detail || data.error || "Could not explain SQL.";
      return;
    }
    box.textContent = `${data.explanation}\n\n— ${data.model} · ${data.elapsedMs} ms (metadata/SQL only, no row data)`;
  } catch (err) {
    box.textContent = `Explanation error: ${err.message}`;
  } finally {
    el("explainSqlBtn").disabled = false;
  }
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

function openPromotePanel() {
  const sql = el("sqlEditor").value.trim();
  el("tplSqlInput").value = sql;
  el("tplDescInput").value = el("questionInput").value.trim();
  el("promoteMessage").textContent = "";
  el("tplParamsList").innerHTML = "";
  el("promotePanel").classList.remove("hidden");
  if (sql) {
    detectTemplateParams();
  }
}

async function detectTemplateParams() {
  const sql = el("tplSqlInput").value.trim();
  const list = el("tplParamsList");
  const msg = el("promoteMessage");
  list.innerHTML = "";
  if (!sql) return;

  try {
    const res = await fetch("/api/v3/templates/inspect-params", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sql })
    });
    const data = await res.json();
    if (!data.valid) {
      msg.style.color = "var(--danger)";
      msg.textContent = `T-SQL parse error: ${(data.errors || []).join(" | ")}`;
      return;
    }

    const params = data.detectedParameters || [];
    msg.style.color = "var(--muted)";
    msg.textContent = params.length
      ? `Detected ${params.length} parameter(s): ${params.join(", ")}`
      : "No @parameters detected — this will be a zero-parameter read-only API.";

    params.forEach((pName) => {
      const row = document.createElement("div");
      row.className = "tpl-param-row";
      row.dataset.paramName = pName;

      const nameEl = document.createElement("input");
      nameEl.type = "text";
      nameEl.className = "search-input";
      nameEl.value = pName;
      nameEl.readOnly = true;

      const typeEl = document.createElement("select");
      typeEl.className = "search-input";
      ["String", "Int", "BigInt", "Decimal", "Bool", "Date", "DateTime", "Guid"].forEach((t) => {
        const opt = document.createElement("option");
        opt.value = t;
        opt.textContent = t;
        if (/year|id|count|qty|top/i.test(pName) && t === "Int") opt.selected = true;
        else if (/date/i.test(pName) && t === "Date") opt.selected = true;
        else if (/amt|amount|price|salary|budget/i.test(pName) && t === "Decimal") opt.selected = true;
        typeEl.appendChild(opt);
      });

      const reqWrap = document.createElement("label");
      reqWrap.style.flexDirection = "row";
      reqWrap.style.alignItems = "center";
      reqWrap.style.gap = "4px";
      const reqEl = document.createElement("input");
      reqEl.type = "checkbox";
      reqEl.checked = true;
      reqWrap.append(reqEl, document.createTextNode("Req"));

      const defEl = document.createElement("input");
      defEl.type = "text";
      defEl.className = "search-input";
      defEl.placeholder = "Default (opt)";

      const minEl = document.createElement("input");
      minEl.type = "text";
      minEl.className = "search-input";
      minEl.placeholder = "Min (opt)";

      const maxEl = document.createElement("input");
      maxEl.type = "text";
      maxEl.className = "search-input";
      maxEl.placeholder = "Max (opt)";

      row.append(nameEl, typeEl, reqWrap, defEl, minEl, maxEl);
      list.appendChild(row);
    });
  } catch (err) {
    msg.style.color = "var(--danger)";
    msg.textContent = `Inspect failed: ${err.message}`;
  }
}

async function savePromotedTemplate() {
  const id = el("tplIdInput").value.trim().toLowerCase();
  const description = el("tplDescInput").value.trim();
  const sql = el("tplSqlInput").value.trim();
  const cacheTtlSeconds = parseInt(el("tplCacheInput").value || "0", 10);
  const maxRows = parseInt(el("tplMaxRowsInput").value || "500", 10);
  const allowedClients = el("tplClientsInput").value
    .split(",")
    .map((s) => s.trim())
    .filter(Boolean);

  const parameters = Array.from(el("tplParamsList").querySelectorAll(".tpl-param-row")).map((row) => {
    const inputs = row.querySelectorAll("input, select");
    const minRaw = inputs[4].value.trim();
    const maxRaw = inputs[5].value.trim();
    return {
      name: inputs[0].value.trim(),
      type: inputs[1].value,
      required: inputs[2].checked,
      defaultValue: inputs[3].value.trim() || null,
      minValue: minRaw === "" ? null : Number(minRaw),
      maxValue: maxRaw === "" ? null : Number(maxRaw)
    };
  });

  const msg = el("promoteMessage");
  try {
    const res = await fetch("/api/v3/templates/promote", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ id, description, sql, parameters, maxRows, cacheTtlSeconds, allowedClients })
    });
    const data = await res.json();
    if (!res.ok) {
      msg.style.color = "var(--danger)";
      msg.textContent = data.error || "Failed to promote template.";
      return;
    }

    msg.style.color = "var(--safe)";
    msg.textContent = `✓ Saved '${data.id}' v${data.version}! Endpoint: POST /api/v3/templates/${data.id}/execute`;
    await loadStatus();
  } catch (err) {
    msg.style.color = "var(--danger)";
    msg.textContent = `Promote failed: ${err.message}`;
  }
}

async function loadTemplates() {
  const list = el("templatesList");
  list.innerHTML = `<p class="empty-state">Loading…</p>`;
  try {
    const res = await fetch("/api/v3/templates");
    const items = await res.json();
    if (!items.length) {
      list.innerHTML = `<p class="empty-state">No V3 templates yet. Generate a SELECT query in Query Assistant and click Promote to V3.</p>`;
      return;
    }

    list.innerHTML = "";
    items.forEach((tpl) => {
      const card = document.createElement("div");
      card.className = `template-card ${tpl.isValid ? "" : "template-invalid"}`;

      const top = document.createElement("div");
      top.className = "dml-header";
      const left = document.createElement("div");
      left.className = "sql-title";

      const title = document.createElement("strong");
      title.textContent = `${tpl.id} (v${tpl.version})`;
      const statusBadge = document.createElement("span");
      statusBadge.className = `badge ${tpl.isValid ? "badge-safe" : "badge-danger"}`;
      statusBadge.textContent = tpl.isValid ? "VALID (READ-ONLY)" : "QUARANTINED";
      const cacheChip = document.createElement("span");
      cacheChip.className = "meta-chip";
      cacheChip.textContent = `Cache: ${tpl.cacheTtlSeconds}s · MaxRows: ${tpl.maxRows}`;
      const clientsChip = document.createElement("span");
      clientsChip.className = "meta-chip";
      clientsChip.textContent = tpl.allowedClients?.length ? `Clients: ${tpl.allowedClients.join(", ")}` : "Clients: any authorized";
      left.append(title, statusBadge, cacheChip, clientsChip);

      const right = document.createElement("div");
      right.className = "btn-group";
      const copyBtn = document.createElement("button");
      copyBtn.className = "btn btn-ghost";
      copyBtn.textContent = "Copy PowerShell";
      copyBtn.addEventListener("click", async () => {
        const bodyObj = {};
        (tpl.parameters || []).forEach((p) => { bodyObj[p.name.replace(/^@/, "")] = p.defaultValue ?? `<${p.type}>`; });
        const ps = `Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:5055/api/v3/templates/${tpl.id}/execute" -Headers @{ "X-Api-Key" = "<YOUR_KEY>" } -ContentType "application/json" -Body '${JSON.stringify({ parameters: bodyObj })}'`;
        await navigator.clipboard.writeText(ps);
        copyBtn.textContent = "Copied!";
        setTimeout(() => { copyBtn.textContent = "Copy PowerShell"; }, 1400);
      });
      const delBtn = document.createElement("button");
      delBtn.className = "btn btn-ghost";
      delBtn.textContent = "Delete";
      delBtn.addEventListener("click", () => deleteTemplate(tpl.id, tpl.version));
      right.append(copyBtn, delBtn);

      top.append(left, right);
      card.appendChild(top);

      if (tpl.description) {
        const desc = document.createElement("div");
        desc.className = "hint-text";
        desc.textContent = tpl.description;
        card.appendChild(desc);
      }

      if (tpl.integrityErrors?.length) {
        const errDiv = document.createElement("div");
        errDiv.style.color = "var(--danger)";
        errDiv.style.fontSize = "12px";
        errDiv.textContent = `Integrity errors: ${tpl.integrityErrors.join(" | ")}`;
        card.appendChild(errDiv);
      }

      if (tpl.driftWarnings?.length) {
        const warnDiv = document.createElement("div");
        warnDiv.style.color = "var(--warn)";
        warnDiv.style.fontSize = "12px";
        warnDiv.textContent = `Drift warnings: ${tpl.driftWarnings.join(" | ")}`;
        card.appendChild(warnDiv);
      }

      const pre = document.createElement("pre");
      pre.textContent = tpl.sql;
      card.appendChild(pre);

      if (tpl.isValid) {
        const execBar = document.createElement("div");
        execBar.className = "tpl-exec-bar";
        const inputs = {};
        (tpl.parameters || []).forEach((p) => {
          const lbl = document.createElement("label");
          lbl.textContent = `${p.name} (${p.type}${p.required ? "*" : ""})`;
          const inp = document.createElement("input");
          inp.type = "text";
          inp.className = "search-input";
          inp.style.width = "150px";
          inp.value = p.defaultValue ?? "";
          inp.placeholder = p.type;
          lbl.appendChild(inp);
          inputs[p.name] = inp;
          execBar.appendChild(lbl);
        });

        const runBtn = document.createElement("button");
        runBtn.className = "btn btn-primary";
        runBtn.textContent = "Run Template";
        runBtn.addEventListener("click", () => executeTemplate(tpl.id, tpl.version, inputs));
        execBar.appendChild(runBtn);
        card.appendChild(execBar);
      }

      list.appendChild(card);
    });
  } catch (err) {
    list.innerHTML = `<p class="empty-state">Could not load templates: ${err.message}</p>`;
  }
}

async function reloadTemplates() {
  await fetch("/api/v3/templates/reload", { method: "POST" });
  await Promise.all([loadTemplates(), loadStatus()]);
}

async function executeTemplate(id, version, inputs) {
  const params = {};
  Object.entries(inputs).forEach(([k, inp]) => {
    const val = inp.value.trim();
    if (val !== "") params[k] = val;
  });

  const panel = el("templateResultPanel");
  const meta = el("templateResultMeta");
  const container = el("templateResultContainer");
  panel.classList.remove("hidden");
  container.innerHTML = `<p class="empty-state">Executing deterministic SQL…</p>`;

  try {
    const res = await fetch(`/api/v3/templates/${encodeURIComponent(id)}/v${version}/execute`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ parameters: params })
    });
    const data = await res.json();
    if (!res.ok) {
      meta.textContent = "Error";
      container.innerHTML = `<p class="empty-state" style="color:var(--danger);">${data.error || data.detail || "Execution failed."}</p>`;
      return;
    }

    const r = data.result;
    meta.textContent = `${data.templateId} v${data.version} · ${r.rowCount} row(s) · ${r.elapsedMilliseconds} ms · ${data.cacheHit ? "CACHE HIT" : "LIVE SQL"}`;
    container.innerHTML = "";
    if (!r.rows.length) {
      container.innerHTML = `<p class="empty-state">0 rows returned.</p>`;
    } else {
      container.appendChild(buildDataTable(r));
    }
  } catch (err) {
    container.innerHTML = `<p class="empty-state" style="color:var(--danger);">${err.message}</p>`;
  }
}

async function deleteTemplate(id, version) {
  await fetch(`/api/v3/templates/${encodeURIComponent(id)}?version=${version}`, { method: "DELETE" });
  await Promise.all([loadTemplates(), loadStatus()]);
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
      const actionTag = e.action ? ` · ${e.action}` : "";
      const status = e.validationPassed ? (e.executionError ? "SQL error" : "PASS") : "BLOCKED";
      const leftSpan = document.createElement("span");
      leftSpan.textContent = `${new Date(e.timestampUtc).toLocaleString()} · ${e.model}${actionTag} · ${status}`;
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
