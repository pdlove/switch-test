"use strict";

// ---------------------------------------------------------------- helpers
const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

async function api(method, url, body) {
  const res = await fetch(url, {
    method,
    headers: { "X-Requested-With": "SwitchUpdater", ...(body !== undefined ? { "Content-Type": "application/json" } : {}) },
    body: body === undefined ? undefined : typeof body === "string" ? body : JSON.stringify(body), // strings: already JSON text
  });
  if (res.status === 401) { location.href = "/login.html"; throw new Error("Not logged in"); }
  let data = null;
  const text = await res.text();
  try { data = text ? JSON.parse(text) : null; } catch { data = text; }
  if (!res.ok) {
    const err = new Error((data && data.error) || text || res.statusText);
    err.status = res.status; err.data = data;
    throw err;
  }
  return data;
}

let toastTimer;
function toast(msg, isError = false) {
  const t = $("#toast");
  t.textContent = msg;
  t.className = "toast" + (isError ? " error" : "");
  t.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => (t.hidden = true), isError ? 6000 : 3000);
}

function fmtDate(d) { return d ? new Date(d).toLocaleString() : ""; }

function fmtBytes(n) {
  if (n == null) return "";
  if (n < 1024) return n + " B";
  if (n < 1024 * 1024) return (n / 1024).toFixed(1) + " KB";
  if (n < 1024 ** 3) return (n / 1024 / 1024).toFixed(1) + " MB";
  return (n / 1024 ** 3).toFixed(1) + " GB";
}

function progressHtml(pct, bytes, total, cls = "") {
  const p = pct == null ? 0 : Math.max(0, Math.min(100, pct));
  const label = pct == null ? fmtBytes(bytes) : p.toFixed(0) + "%";
  return `<div class="progress"><div class="bar ${cls}"><div style="width:${p}%"></div></div>` +
         `<span class="pct" title="${esc(fmtBytes(bytes))}${total ? " of " + esc(fmtBytes(total)) : ""}">${esc(label)}</span></div>`;
}

// ---------------------------------------------------------------- state
let state = null;
let settings = null;
let selectedId = null;
const ticked = new Set();     // ticked switches: Start / Reset / Retry / Run script act on these when any are ticked
let lastTicked = null;        // anchor for shift-click ranges
let listVersion = null;       // switch ids are reassigned when the list is re-applied: drop the ticks then
const MODE_TEXT = { Full: "Full update", StageOnly: "Stage only", ActivateStaged: "Activate staged" };

// ---------------------------------------------------------------- tabs
function showTab(name) {
  $$(".tabs button").forEach(b => b.classList.toggle("active", b.dataset.tab === name));
  $$(".tab").forEach(s => s.classList.toggle("active", s.id === "tab-" + name));
  if (name === "types") loadFirmwareList();
  if (name === "firmware") loadFirmware();
  if (name === "configs") loadConfigs();
  if (name === "tables") loadTables();
}
$("#tabs").addEventListener("click", e => { if (e.target.dataset.tab) showTab(e.target.dataset.tab); });
document.addEventListener("click", e => {
  const g = e.target.closest("[data-goto]");
  if (g) { e.preventDefault(); showTab(g.dataset.goto); }
});

// ---------------------------------------------------------------- live updates (SSE)
function connect() {
  const es = new EventSource("/api/events");
  es.onopen = () => { $("#connBadge").textContent = "live"; $("#connBadge").className = "badge ok"; };
  es.onmessage = ev => { state = JSON.parse(ev.data); render(); };
  es.onerror = () => {
    $("#connBadge").textContent = "reconnecting…";
    $("#connBadge").className = "badge bad";
    if (es.readyState === EventSource.CLOSED) setTimeout(connect, 3000);
  };
}

function selectionIds() { return ticked.size ? [...ticked] : null; }

function render() {
  if (!state) return;
  const running = state.isRunning;
  if (listVersion !== state.listVersion) {
    if (listVersion !== null && ticked.size) toast("The switch list changed, so the selection was cleared");
    listVersion = state.listVersion;
    ticked.clear();
    lastTicked = null;
  }

  // toolbar: with ticked switches, Start / Reset / Retry act on those only
  const n = ticked.size;
  $("#startBtn").disabled = running;
  $("#startBtn").textContent = n ? `Start ${n} selected` : "Start";
  $("#stopBtn").disabled = !running || state.isStopping;
  $("#abortBtn").disabled = !running;
  $("#retryBtn").disabled = running;
  $("#retryBtn").textContent = n ? "Retry failed (selected)" : "Retry failed";
  $("#resetBtn").disabled = running;
  $("#resetBtn").textContent = n ? `Reset ${n} selected` : "Reset all";
  $("#scriptBtn").disabled = running || ticked.size === 0;
  $("#scriptBtn").textContent = ticked.size ? `Run script on ${ticked.size} selected…` : "Run script on selected…";
  $("#subnetsInput").disabled = running;
  $$("[data-quick]").forEach(cb => (cb.disabled = running));
  $$("fieldset.lockable").forEach(f => (f.disabled = running));
  $("#uiPwConfig").hidden = !state.uiPasswordFromConfig;
  $("#uiPwFields").disabled = state.uiPasswordFromConfig;

  // TFTP badge
  const t = state.tftp, tb = $("#tftpBadge");
  if (!t.enabled) { tb.textContent = "TFTP off"; tb.className = "badge"; tb.title = "Built-in TFTP server disabled"; }
  else if (t.listening) { tb.textContent = `TFTP :${t.port}`; tb.className = "badge ok"; tb.title = `Serving ${t.root}\nBackups to ${t.backups}`; }
  else { tb.textContent = `TFTP :${t.port} error`; tb.className = "badge bad"; tb.title = t.error || ""; }

  renderModeNote();

  // summary
  const c = state.counts;
  $("#summary").innerHTML =
    `<span><b>${c.total}</b> switches</span><span><b>${c.running}</b> running</span><span><b>${c.queued}</b> queued</span>` +
    `<span><b>${c.success}</b> ok</span><span><b>${c.warning}</b> warning</span><span><b>${c.failed}</b> failed</span>` +
    `<span><b>${c.cancelled}</b> cancelled</span><span><b>${c.pending}</b> pending</span>` +
    (state.isStopping ? `<span>stopping after running switches…</span>` : "") +
    (!running && state.lastRunFolder ? `<span>logs: <span class="mono small">${esc(state.lastRunFolder)}</span></span>` : "") +
    (t.enabled && !t.listening && t.error ? `<span class="error">${esc(t.error)}</span>` : "") +
    (state.lastError ? `<span class="error">${esc(state.lastError)}</span>` : "");

  renderSwitches();
  renderTransfers();
  renderDetail();

  if (document.activeElement !== $("#listText") && $("#listErrors").dataset.v !== state.listErrors) {
    $("#listErrors").textContent = state.listErrors;
    $("#listErrors").dataset.v = state.listErrors;
  }
  renderCredentialState();
  renderTypeNav();
}

function renderModeNote() {
  const mode = settings?.upgradeMode ?? "Full";
  const note = $("#modeNote");
  $("#modeSelect").classList.toggle("dim", !settings?.doUpgrade);
  if (!settings?.doUpgrade || mode === "Full") { note.hidden = true; return; }
  const cannot = state.types.filter(t => !t.canStage).map(t => t.name);
  const staged = state.switches.filter(s => s.stagedFirmware).length;
  note.hidden = false;
  note.innerHTML = mode === "StageOnly"
    ? `<b>Stage only:</b> firmware is downloaded and installed but the switches are not rebooted; pre/post-update commands wait for the Activate run.` +
      (cannot.length ? ` ${esc(cannot.join(", "))} can't stage and will be skipped.` : "")
    : `<b>Activate staged:</b> ${staged} switch${staged === 1 ? " has" : "es have"} staged firmware and will reboot into it.
       Others get a full update.`;
}

function stageCell(s) {
  let html = esc(s.stageText);
  if (s.progress != null && (s.stage === "DownloadingFile" || s.stage === "ValidatingFile")) {
    html = `<div>${esc(s.stageText)}</div>` + progressHtml(s.progress, s.transferBytes, s.transferTotal, s.stage === "ValidatingFile" ? "done" : "");
  }
  return html;
}

function renderSwitches() {
  const ids = new Set(state.switches.map(s => s.id));
  for (const id of [...ticked]) if (!ids.has(id)) ticked.delete(id); // list was re-applied
  const all = $("#selAll");
  all.checked = ticked.size > 0 && ticked.size === state.switches.length;
  all.indeterminate = ticked.size > 0 && ticked.size < state.switches.length;
  const rows = state.switches.map(s => `
    <tr data-id="${s.id}" class="${s.id === selectedId ? "selected" : ""} ${ticked.has(s.id) ? "ticked" : ""}">
      <td class="sel"><input type="checkbox" data-tick="${s.id}" ${ticked.has(s.id) ? "checked" : ""}></td>
      <td><span class="pill ${s.status}">${s.status}</span></td>
      <td>${esc(s.name)}${s.configChange.startsWith("+") ? ` <span class="tag warn" title="Configuration changed since the previous backup">config ${esc(s.configChange)}</span>` : ""}${s.templateResult && !s.templateResult.startsWith("matches") ? ` <span class="tag warn" title="Backup checked against the switch type's template">template: ${esc(s.templateResult)}</span>` : ""}</td>
      <td class="mono small">${esc(s.host)}</td>
      <td>${esc(s.typeText)}</td>
      <td class="mono small">${esc(s.subnet)}</td>
      <td class="stage-col">${stageCell(s)}</td>
      <td class="mono small">${s.versionBefore ? esc(s.versionBefore)
        : s.knownVersion ? `<span class="help" title="Last seen on the switch${s.lastActivityAt ? " " + esc(fmtDate(s.lastActivityAt)) : ""}">${esc(s.knownVersion)}</span>` : ""}</td>
      <td class="mono small">${s.versionAfter ? esc(s.versionAfter)
        : s.stagedFirmware ? `<span class="staged" title="Staged ${esc(fmtDate(s.stagedAt))}; activates at the next reboot">staged: ${esc(s.stagedFirmware)}</span>` : ""}</td>
      <td class="num">${esc(s.elapsed)}</td>
      <td class="small" title="${esc(s.lastMessage)}">${lastActivityHtml(s)}</td>
      <td class="msg" title="${esc(s.message)}">${esc(s.message)}</td>
    </tr>`).join("");
  const tbody = $("#switchTable tbody");
  if (tbody.dataset.html !== rows) { tbody.innerHTML = rows; tbody.dataset.html = rows; }
  $("#emptyList").hidden = state.switches.length > 0;
  if (selectedId == null && state.switches.length) select(state.switches[0].id);
}

function lastActivityHtml(s) {
  if (!s.lastActivityAt) return '<span class="help">never</span>';
  return `<span class="dot ${esc(s.lastStatus)}"></span>${esc(s.lastAction)} · ${esc(fmtShort(s.lastActivityAt))}`;
}

/** Date and time without seconds; just the time for today. */
function fmtShort(d) {
  const t = new Date(d), now = new Date();
  const time = t.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  return t.toDateString() === now.toDateString() ? time : `${t.toLocaleDateString()} ${time}`;
}

function renderTransfers() {
  const list = state.tftp.transfers;
  $("#noTransfers").hidden = list.length > 0;
  $("#transferTable").hidden = list.length === 0;
  const rows = list.map(t => {
    const cls = t.state === "Completed" ? "done" : t.state === "Failed" ? "failed" : "";
    const pct = t.percent ?? (t.state === "Completed" ? 100 : null);
    return `<tr>
      <td>${esc(t.switchName || "—")}</td>
      <td class="mono small">${esc(t.client)}</td>
      <td>${t.direction === "Download" ? "Firmware ↓" : "Backup ↑"}</td>
      <td class="mono small">${esc(t.file)}</td>
      <td class="stage-col">${progressHtml(pct, t.bytes, t.total, cls)}</td>
      <td class="num">${t.rttMs != null ? t.rttMs + " ms" : "—"}</td>
      <td class="num">${t.retransmits ? `<span class="warn-text">${t.retransmits}</span>` : "0"}</td>
      <td title="${esc(t.error || "")}">${esc(t.state)}${t.error ? ": " + esc(t.error) : ""}</td>
    </tr>`;
  }).join("");
  const tbody = $("#transferTable tbody");
  if (tbody.dataset.html !== rows) { tbody.innerHTML = rows; tbody.dataset.html = rows; }
}

$("#switchTable tbody").addEventListener("click", e => {
  const cb = e.target.closest("[data-tick]");
  if (cb) {
    const id = Number(cb.dataset.tick);
    const order = state.switches.map(s => s.id);
    if (e.shiftKey && lastTicked != null && order.includes(lastTicked)) {
      // shift-click: set the whole range to this box's new state
      const [a, b] = [order.indexOf(lastTicked), order.indexOf(id)].sort((x, y) => x - y);
      for (const i of order.slice(a, b + 1)) cb.checked ? ticked.add(i) : ticked.delete(i);
    } else {
      cb.checked ? ticked.add(id) : ticked.delete(id);
    }
    lastTicked = id;
    render();
    return;
  }
  if (e.target.closest("td.sel")) return;
  const tr = e.target.closest("tr[data-id]");
  if (tr) select(Number(tr.dataset.id));
});
$("#selAll").addEventListener("change", e => {
  ticked.clear();
  if (e.target.checked) state.switches.forEach(s => ticked.add(s.id));
  render();
});

// ---------------------------------------------------------------- run script on selected
$("#scriptBtn").addEventListener("click", () => {
  const sel = state.switches.filter(s => ticked.has(s.id));
  if (!sel.length) return;
  const names = sel.map(s => s.name || s.host);
  $("#scriptTargets").textContent = `${sel.length} switch${sel.length > 1 ? "es" : ""}: ` +
    (names.length > 8 ? names.slice(0, 8).join(", ") + `, and ${names.length - 8} more` : names.join(", "));
  const types = [...new Set(sel.map(s => s.typeText))];
  $("#scriptMixed").hidden = types.length < 2;
  $("#scriptMixed").textContent = `The selection mixes ${types.join(" and ")} switches, which may need different commands (e.g. FortiSwitch "execute reboot", CBS "reload").`;
  $("#scriptText").value = settings?.scriptText ?? "execute reboot";
  $("#scriptWait").checked = !!settings?.scriptWaitForReboot;
  $("#scriptDialog").showModal();
  $("#scriptText").focus();
});
$("#scriptCancel").addEventListener("click", () => $("#scriptDialog").close());
$("#scriptForm").addEventListener("submit", e => {
  e.preventDefault();
  if (!$("#scriptText").value.trim()) { toast("Enter at least one command.", true); return; }
  $("#scriptDialog").close();
  runScript();
});

async function runScript(credentials) {
  const body = {
    ids: [...ticked],
    script: $("#scriptText").value,
    waitForReboot: $("#scriptWait").checked,
    credentials: credentials ?? [],
  };
  try {
    await api("POST", "/api/script", body);
    if (settings) { settings.scriptText = body.script; settings.scriptWaitForReboot = body.waitForReboot; }
    toast(`Script started on ${body.ids.length} switch${body.ids.length > 1 ? "es" : ""}`);
  } catch (e) {
    if (e.status === 409 && e.data?.missing) askPasswords(e.data.missing, runScript);
    else toast(e.message, true);
  }
}

// ---------------------------------------------------------------- detail + log
let log = { id: null, gen: -1, next: 0, busy: false };

function select(id) {
  selectedId = id;
  $$("#switchTable tbody tr").forEach(tr => tr.classList.toggle("selected", Number(tr.dataset.id) === id));
  $("#switchTable tbody").dataset.html = ""; // force row classes to refresh next render
  log = { id, gen: -1, next: 0, busy: false };
  $("#logCommitted").textContent = "";
  $("#logPartial").textContent = "";
  renderDetail();
  pollLog();
}

function renderDetail() {
  const s = state?.switches.find(x => x.id === selectedId);
  $("#detailEmpty").hidden = !!s;
  $("#detailBody").hidden = !s;
  if (!s) return;
  $("#dName").textContent = s.name;
  $("#dStatus").textContent = s.status;
  $("#dStatus").className = "pill " + s.status;
  $("#dStage").textContent = s.stageText || "Not started";
  $("#dProgress").innerHTML = s.progress != null && (s.stage === "DownloadingFile" || s.stage === "ValidatingFile")
    ? progressHtml(s.progress, s.transferBytes, s.transferTotal, s.stage === "ValidatingFile" ? "done" : "") +
      `<div class="stage-sub">${esc(fmtBytes(s.transferBytes))}${s.transferTotal ? " of " + esc(fmtBytes(s.transferTotal)) : ""}</div>`
    : "";
  $("#dMessage").textContent = s.message === s.stageText ? "" : s.message;
  $("#dHost").textContent = s.host;
  $("#dHostname").textContent = s.hostname;
  $("#dType").textContent = s.typeText;
  $("#dModel").textContent = s.model;
  $("#dSsh").textContent = s.sshConnected ? "Connected" : "Not connected";
  $("#dUser").textContent = s.sshUser;
  $("#dServer").textContent = s.sshServerVersion;
  $("#dKey").textContent = s.sshHostKey;
  $("#dSubnet").textContent = s.subnet;
  $("#dVersion").textContent = s.versionBefore || s.versionAfter ? `${s.versionBefore}  →  ${s.versionAfter}`
    : s.knownVersion ? `${s.knownVersion} (last seen)` : "";
  $("#dLast").innerHTML = s.lastActivityAt
    ? `${esc(s.lastAction)}, ${esc(s.lastStatus ?? "")} · ${esc(fmtDate(s.lastActivityAt))}<div class="help">${esc(s.lastMessage)}</div>`
    : "—";
  $("#dFirmware").textContent = s.firmware;
  $("#dBackup").textContent = s.backupFile;
  $("#dConfig").innerHTML = s.configVersionId
    ? `${esc(s.configChange)}${s.templateResult ? `; ${esc(s.templateResult)}` : ""} <button type="button" class="link" data-open-config="${esc(s.hostKey)}" data-version="${s.configVersionId}">view in Configs</button>`
    : "—";
  $("#dStaged").innerHTML = s.stagedFirmware
    ? `<span class="mono">${esc(s.stagedFirmware)}</span> since ${esc(fmtDate(s.stagedAt))}
       <button type="button" class="link" id="forgetStaged" ${state.isRunning ? "disabled" : ""} title="Use this if the image was activated or removed outside this tool">Forget</button>`
    : "—";
}
document.addEventListener("click", e => {
  const oc = e.target.closest("[data-open-config]");
  if (oc) { showTab("configs"); loadConfigs().then(() => openConfig(oc.dataset.openConfig, Number(oc.dataset.version))); return; }
  if (e.target.id === "forgetStaged" && selectedId != null) post("/api/forget-staged", { ids: [selectedId] });
});

async function pollLog() {
  if (log.id == null || log.busy) return;
  log.busy = true;
  const id = log.id;
  try {
    const r = await api("GET", `/api/switches/${id}/log?gen=${log.gen}&from=${log.next}`);
    if (id !== log.id) return;
    const pre = $("#log");
    const atBottom = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 40;
    if (r.reset) $("#logCommitted").textContent = "";
    if (r.committed) $("#logCommitted").append(r.committed);
    $("#logPartial").textContent = r.partial;
    log.gen = r.gen;
    log.next = r.next;
    if ($("#followLog").checked && (atBottom || r.reset)) pre.scrollTop = pre.scrollHeight;
  } catch { /* retry next tick */ }
  finally { log.busy = false; }
}
setInterval(pollLog, 1000);
$("#followLog").addEventListener("change", () => { if ($("#followLog").checked) $("#log").scrollTop = $("#log").scrollHeight; });

// ---------------------------------------------------------------- run control
async function post(url, body) {
  try { return await api("POST", url, body); }
  catch (e) { toast(e.message, true); throw e; }
}

$("#startBtn").addEventListener("click", () => startRun());
$("#stopBtn").addEventListener("click", () => post("/api/stop"));
$("#abortBtn").addEventListener("click", () => {
  if (confirm("Abort all running switches now?\n\nAvoid this while a switch is writing firmware.")) post("/api/abort");
});
$("#retryBtn").addEventListener("click", () => post("/api/retry", { ids: selectionIds() }));
$("#resetBtn").addEventListener("click", () => {
  const ids = selectionIds();
  const busy = state.switches.filter(s => (!ids || ticked.has(s.id)) && s.status !== "Pending").length;
  if (!ids && busy && !confirm(`Reset all ${state.switches.length} switches? ${busy} have results that will be cleared.\n\n(Tick switches first to reset only those.)`)) return;
  post("/api/reset", { ids });
});

async function startRun(credentials) {
  const ids = selectionIds();
  try {
    const r = await api("POST", "/api/start", { credentials: credentials ?? [], ids });
    const mode = settings?.doUpgrade ? MODE_TEXT[settings.upgradeMode] ?? "" : "";
    toast(`Run started: ${r?.count ?? ""} switch${r?.count === 1 ? "" : "es"}${mode && mode !== "Full update" ? " (" + mode + ")" : ""}`);
  } catch (e) {
    if (e.status === 409 && e.data?.missing) askPasswords(e.data.missing, startRun);
    else toast(e.message, true);
  }
}

let afterPasswords = startRun;
function askPasswords(missing, then) {
  afterPasswords = then;
  const fields = $("#pwFields");
  const auto = state.switches.some(s => s.autoDetect);
  fields.innerHTML = (auto ? `<p class="help small">Switches listed as <b>auto</b> need the password of every type that can be detected.</p>` : "") +
    missing.map(m => `
    <h4>${esc(m.name)}</h4>
    <div class="row"><label>Username</label><input type="text" data-type="${m.type}" data-f="username" value="${esc(m.username)}"></div>
    <div class="row"><label>Password</label><input type="password" data-type="${m.type}" data-f="password" autocomplete="off"></div>`).join("");
  $("#pwError").hidden = true;
  const dlg = $("#pwDialog");
  dlg.showModal();
  $('input[data-f="password"]', fields)?.focus();
}

$("#pwCancel").addEventListener("click", () => $("#pwDialog").close());
$("#pwForm").addEventListener("submit", e => {
  e.preventDefault();
  const creds = {};
  $$("#pwFields input").forEach(i => {
    creds[i.dataset.type] ??= { type: i.dataset.type };
    creds[i.dataset.type][i.dataset.f] = i.value;
  });
  const list = Object.values(creds);
  if (list.some(c => !c.password)) { $("#pwError").hidden = false; return; }
  for (const c of list) c.remember = $("#pwRemember").checked;
  $("#pwDialog").close();
  afterPasswords(list);
});

// ---------------------------------------------------------------- firmware files
let fw = null;

async function loadFirmware() {
  try { fw = await api("GET", "/api/firmware"); renderFirmware(); }
  catch (e) { toast(e.message, true); }
}
setInterval(() => { if ($("#tab-firmware").classList.contains("active")) loadFirmware(); }, 5000);
$("#fwRefresh").addEventListener("click", loadFirmware);

function renderFirmware() {
  if (!fw) return;
  $("#fwInfo").innerHTML = `Folder <span class="mono">${esc(fw.root)}</span>` +
    (fw.freeBytes != null ? ` · ${esc(fmtBytes(fw.freeBytes))} free` : "") +
    (fw.tftpEnabled ? "" : ` · <span class="warn-text">the built-in TFTP server is off, so these files aren't being served</span>`);
  $("#fwMissing").hidden = fw.missing.length === 0;
  $("#fwMissing").innerHTML = `<b>Missing firmware:</b> ` + fw.missing.map(m =>
    `<span class="mono">${esc(m.file)}</span> (${esc(m.usedBy.join("; "))})`).join(", ");
  const typeOpts = (settings?.types ?? []).map(t => `<option value="${esc(t.key)}">${esc(t.displayName || t.key)}</option>`).join("");
  const rows = fw.files.map(f => `
    <tr data-path="${esc(f.path)}">
      <td class="mono small">${esc(f.path)}${f.downloading ? ' <span class="tag ok">downloading</span>' : ""}
        <div class="sums mono small" data-sums></div></td>
      <td class="fw-version">
        <input type="text" class="mono" data-fw-version value="${esc(f.version ?? "")}" maxlength="64"
          placeholder="${esc(f.fallback ?? "not set")}" title="Enter to save; empty to clear">
        ${!f.version && f.suggested ? `<button type="button" class="link" data-fw="use" data-v="${esc(f.suggested)}" title="Taken from the file name">use ${esc(f.suggested)}</button>` : ""}
      </td>
      <td class="num">${esc(fmtBytes(f.size))}</td>
      <td class="small">${esc(fmtDate(f.modified))}</td>
      <td class="small">${f.usedBy.length ? esc(f.usedBy.join("; ")) : '<span class="help">not used</span>'}</td>
      <td class="fw-actions">
        <button type="button" data-fw="sum">Checksums</button>
        <button type="button" data-fw="rename">Rename…</button>
        <select data-fw="default" title="Make this the default firmware of a switch type"><option value="">Default for…</option>${typeOpts}</select>
        <button type="button" data-fw="delete" class="danger">Delete</button>
      </td>
    </tr>`).join("");
  const tbody = $("#fwTable tbody");
  if (tbody.contains(document.activeElement) && document.activeElement.matches("input")) return; // don't disturb typing
  if (tbody.dataset.html !== rows) {
    // keep checksums that were already shown
    const sums = Object.fromEntries($$("tr[data-path]", tbody).map(tr => [tr.dataset.path, $("[data-sums]", tr).innerHTML]));
    tbody.innerHTML = rows; tbody.dataset.html = rows;
    $$("tr[data-path]", tbody).forEach(tr => { if (sums[tr.dataset.path]) $("[data-sums]", tr).innerHTML = sums[tr.dataset.path]; });
  }
  $("#fwEmpty").hidden = fw.files.length > 0;
  $("#fwTable").hidden = fw.files.length === 0;
}

$("#fwTable").addEventListener("click", async e => {
  const b = e.target.closest("button[data-fw]");
  if (!b) return;
  const path = b.closest("tr").dataset.path;
  try {
    if (b.dataset.fw === "sum") {
      b.disabled = true; b.textContent = "Calculating…";
      const s = await api("GET", "/api/firmware/checksum?path=" + encodeURIComponent(path));
      $("[data-sums]", b.closest("tr")).innerHTML = `MD5 ${esc(s.md5)}<br>SHA-256 ${esc(s.sha256)}`;
      b.textContent = "Checksums"; b.disabled = false;
    } else if (b.dataset.fw === "use") {
      await saveFirmwareVersion(path, b.dataset.v);
    } else if (b.dataset.fw === "rename") {
      const name = prompt(`New name for ${path}:`, path.split("/").pop());
      if (!name || name === path.split("/").pop()) return;
      const r = await api("POST", "/api/firmware/rename", { path, newName: name });
      toast(`Renamed to ${r.path}` + (r.updatedTypes.length ? `; default firmware updated for ${r.updatedTypes.join(", ")}` : ""));
      if (r.updatedTypes.length) await loadSettings();
      loadFirmware();
    } else if (b.dataset.fw === "delete") {
      const f = fw.files.find(x => x.path === path);
      if (!confirm(`Delete ${path}?` + (f?.usedBy.length ? `\n\nIt is used by: ${f.usedBy.join("; ")}.` : ""))) return;
      await api("DELETE", "/api/firmware?path=" + encodeURIComponent(path));
      toast(`Deleted ${path}`);
      loadFirmware();
    }
  } catch (err) {
    toast(err.message, true);
    if (b.dataset.fw === "sum") { b.textContent = "Checksums"; b.disabled = false; }
  }
});

async function saveFirmwareVersion(path, version) {
  try {
    await api("PUT", "/api/firmware/version", { path, version });
    toast(version ? `Target version of ${path}: ${version}` : `Target version of ${path} cleared`);
  } catch (err) { toast(err.message, true); }
  await loadFirmware();
}
$("#fwTable").addEventListener("keydown", e => {
  if (e.key === "Enter" && e.target.matches("[data-fw-version]")) e.target.blur();
  if (e.key === "Escape" && e.target.matches("[data-fw-version]")) {
    e.target.value = fw.files.find(f => f.path === e.target.closest("tr").dataset.path)?.version ?? "";
    e.target.blur();
  }
});
$("#fwTable").addEventListener("focusout", e => {
  if (!e.target.matches("[data-fw-version]")) return;
  const path = e.target.closest("tr").dataset.path;
  const v = e.target.value.trim();
  if (v !== (fw.files.find(f => f.path === path)?.version ?? "")) saveFirmwareVersion(path, v);
});

$("#fwTable").addEventListener("change", async e => {
  const sel = e.target.closest('select[data-fw="default"]');
  if (!sel || !sel.value) return;
  const path = sel.closest("tr").dataset.path, key = sel.value;
  sel.value = "";
  const s = structuredClone(settings);
  const t = s.types.find(x => x.key === key);
  if (!t) return;
  if (t.firmwareFile && t.firmwareFile !== path && !confirm(`${t.displayName || t.key} currently uses ${t.firmwareFile}. Use ${path} instead?`)) return;
  t.firmwareFile = path;
  if (await saveSettings(s, true)) { toast(`${path} is now the default firmware for ${t.displayName || t.key}`); loadFirmware(); }
});

// ---- uploads (raw file body, so large images stream to disk; one at a time)
$("#fwFiles").addEventListener("change", e => { const files = [...e.target.files]; e.target.value = ""; uploadFirmware(files); });
const drop = $("#fwDrop");
["dragenter", "dragover"].forEach(ev => drop.addEventListener(ev, e => { e.preventDefault(); drop.classList.add("over"); }));
["dragleave", "drop"].forEach(ev => drop.addEventListener(ev, e => { e.preventDefault(); drop.classList.toggle("over", false); }));
drop.addEventListener("drop", e => uploadFirmware([...e.dataTransfer.files]));

async function uploadFirmware(files) {
  for (const f of files) {
    const exists = fw?.files.some(x => x.path === f.name);
    if (exists && !confirm(`${f.name} already exists. Replace it?`)) continue;
    const row = document.createElement("div");
    row.className = "upload-row";
    row.innerHTML = `<span class="mono small">${esc(f.name)}</span><div class="prog">${progressHtml(0, 0, f.size)}</div>`;
    $("#fwUploads").append(row);
    try {
      await putFile(f, exists, loaded => {
        $(".prog", row).innerHTML = progressHtml(f.size ? loaded * 100 / f.size : 100, loaded, f.size);
      });
      toast(`Uploaded ${f.name}`);
    } catch (err) {
      toast(`${f.name}: ${err.message}`, true);
    }
    row.hidden = true;
    $("#fwUploads").replaceChildren(...[...$("#fwUploads").children].filter(c => !c.hidden));
    await loadFirmware();
  }
}

function putFile(file, overwrite, onProgress) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open("PUT", `/api/firmware/${encodeURIComponent(file.name)}${overwrite ? "?overwrite=true" : ""}`);
    xhr.setRequestHeader("X-Requested-With", "SwitchUpdater");
    xhr.setRequestHeader("Content-Type", "application/octet-stream");
    xhr.upload.onprogress = e => onProgress(e.loaded);
    xhr.onload = () => {
      if (xhr.status === 401) { location.href = "/login.html"; return; }
      if (xhr.status >= 200 && xhr.status < 300) resolve();
      else { let m = xhr.statusText; try { m = JSON.parse(xhr.responseText).error || m; } catch { } reject(new Error(m)); }
    };
    xhr.onerror = () => reject(new Error("Upload failed (connection lost)"));
    xhr.send(file);
  });
}

// ---------------------------------------------------------------- LLDP / ARP / MAC tables
const tbl = { switches: [], key: null, snap: null, view: "lldp", following: true };

async function loadTables() {
  try { tbl.switches = await api("GET", "/api/tables"); renderTableSwitches(); }
  catch (e) { toast(e.message, true); }
}
setInterval(() => { if ($("#tab-tables").classList.contains("active")) loadTables(); }, 10000);

function renderTableSwitches() {
  const q = $("#tblFilter").value.trim().toLowerCase();
  const list = tbl.switches.filter(s => !q || [s.name, s.hostname, s.host].some(x => (x || "").toLowerCase().includes(q)));
  $("#tblCount").textContent = tbl.switches.length ? `(${tbl.switches.length})` : "";
  $("#tblNone").hidden = tbl.switches.length > 0;
  $("#tblExportAll").hidden = tbl.switches.length === 0;
  const html = list.map(s => `
    <button type="button" class="type-item ${s.switch === tbl.key ? "active" : ""}" data-tbl-switch="${esc(s.switch)}">
      <span class="type-name">${esc(s.name || s.hostname || s.host)}</span>
      <span class="type-meta"><span class="mono">${esc(s.host)}</span> · ${esc(s.type)}</span>
      <span class="type-meta">${s.lldp} LLDP · ${s.arp} ARP · ${s.mac} MAC</span>
      <span class="type-meta">${esc(fmtDate(s.collectedUtc))}${s.errors ? ' <span class="tag warn" title="' + esc(s.errors) + '">problems</span>' : ""}</span>
    </button>`).join("");
  const el = $("#tblSwitches");
  if (el.dataset.html !== html) { el.innerHTML = html; el.dataset.html = html; }
  // A newer collection for the open switch: show it (unless an older one was picked).
  const cur = tbl.switches.find(s => s.switch === tbl.key);
  if (cur && tbl.snap && tbl.following && cur.id !== tbl.snap.id) openTables(tbl.key);
}
$("#tblFilter").addEventListener("input", renderTableSwitches);
$("#tblSwitches").addEventListener("click", e => {
  const b = e.target.closest("[data-tbl-switch]");
  if (b) openTables(b.dataset.tblSwitch);
});

function showTableControls(on) {
  for (const id of ["#tblExport", "#tblDelete", "#tblTabs", "#tblRowFilter", "#tblWhenLabel"]) $(id).hidden = !on;
}

async function openTables(key, id) {
  tbl.key = key;
  tbl.following = id == null;
  $("#tblSwitches").dataset.html = "";
  renderTableSwitches();
  try {
    const [history, snap] = await Promise.all([
      api("GET", "/api/tables/history?switch=" + encodeURIComponent(key)),
      api("GET", "/api/tables/collection?" + (id != null ? "id=" + id : "switch=" + encodeURIComponent(key))),
    ]);
    if (key !== tbl.key) return;
    tbl.snap = snap;
    $("#tblWhen").innerHTML = history.map((h, i) =>
      `<option value="${h.id}" ${h.id === snap.id ? "selected" : ""}>${esc(fmtDate(h.collectedUtc))}${i === 0 ? " (newest)" : ""}${h.errors ? " ⚠" : ""}</option>`).join("");
    $("#tblTitle").textContent = `${snap.name || snap.hostname || snap.host} (${snap.host})${snap.model ? " · " + snap.model : ""}`;
    showTableControls(true);
    $("#tblExport").href = "/api/tables/export?switch=" + encodeURIComponent(key);
    $("#tblErrors").hidden = !snap.errors;
    $("#tblErrors").textContent = snap.errors ? "Problems: " + snap.errors : "";
    renderTableRows();
  } catch (e) { toast(e.message, true); }
}
$("#tblWhen").addEventListener("change", e => openTables(tbl.key, Number(e.target.value)));
$("#tblTabs").addEventListener("click", e => {
  const b = e.target.closest("[data-tbl]");
  if (!b) return;
  tbl.view = b.dataset.tbl;
  $$("#tblTabs button").forEach(x => x.classList.toggle("active", x === b));
  renderTableRows();
});
$("#tblRowFilter").addEventListener("input", () => renderTableRows());
$("#tblDelete").addEventListener("click", async () => {
  const s = tbl.switches.find(x => x.switch === tbl.key);
  if (!confirm(`Delete all collected tables of ${s?.name || tbl.key}?`)) return;
  try {
    await api("DELETE", "/api/tables?switch=" + encodeURIComponent(tbl.key));
    tbl.key = null;
    tbl.snap = null;
    $("#tblBody").innerHTML = "";
    $("#tblTitle").textContent = "Select a switch";
    showTableControls(false);
    $("#tblErrors").hidden = true;
    loadTables();
  } catch (e) { toast(e.message, true); }
});

/** Natural order for port names (port2 before port10, gi1/0/2 before gi1/0/10). */
const portKey = p => String(p || "").replace(/\d+/g, d => d.padStart(6, "0"));
const byPort = (a, b) => portKey(a).localeCompare(portKey(b));

function renderTableRows() {
  const snap = tbl.snap;
  if (!snap) return;
  const q = $("#tblRowFilter").value.trim().toLowerCase();
  const hit = cells => !q || cells.some(c => String(c ?? "").toLowerCase().includes(q));
  const ipByMac = {};
  for (const a of snap.arp) ipByMac[a.macAddress] = a.ipAddress;
  const idx = v => v == null || v === 0 ? '<span class="help">–</span>' : esc(v);
  const table = (head, rows, empty) => rows.length
    ? `<table class="grid compact"><thead><tr>${head.map(h => `<th>${h}</th>`).join("")}</tr></thead><tbody>${rows.join("")}</tbody></table>`
    : `<div class="empty">${empty}</div>`;
  let html;
  if (tbl.view === "lldp") {
    const rows = snap.connections.filter(c => c.detectionType === "Lldp")
      .sort((a, b) => byPort(a.localPortName, b.localPortName))
      .filter(c => hit([c.localPortName, c.remoteSystemName, c.remoteChassisId, c.remotePortId, c.remotePortDescription, c.remoteMgmtIp]))
      .map(c => `<tr><td class="mono">${esc(c.localPortName)}</td><td class="num small">${idx(c.localIfIndex)}</td>
        <td>${esc(c.remoteSystemName || "")}</td><td class="mono small">${esc(c.remoteChassisId || "")}</td>
        <td class="mono">${esc(c.remotePortId || "")}</td><td class="small">${esc(c.remotePortDescription || "")}</td>
        <td class="mono small">${esc(c.remoteMgmtIp || "")}</td></tr>`);
    html = table(["Local port", "ifIndex", "Neighbor", "Chassis ID", "Remote port", "Port description", "Mgmt IP"], rows, "No LLDP neighbors.");
  } else if (tbl.view === "arp") {
    const rows = [...snap.arp].sort((a, b) => portKey(a.ipAddress).localeCompare(portKey(b.ipAddress)))
      .filter(a => hit([a.ipAddress, a.macAddress, a.portName, a.vlanId]))
      .map(a => `<tr><td class="mono">${esc(a.ipAddress)}</td><td class="mono">${esc(a.macAddress)}</td>
        <td class="mono">${esc(a.portName || "")}</td><td class="num">${esc(a.vlanId ?? "")}</td><td class="num small">${idx(a.ifIndex)}</td></tr>`);
    html = table(["IP address", "MAC address", "Interface", "VLAN", "ifIndex"], rows, "No ARP entries.");
  } else if (tbl.view === "mac") {
    const rows = [...snap.macTable].sort((a, b) => byPort(a.portName, b.portName) || a.vlanId - b.vlanId)
      .filter(m => hit([m.mac, m.portName, m.vlanId, m.flags, ipByMac[m.mac]]))
      .map(m => `<tr><td class="mono">${esc(m.portName)}</td><td class="num">${esc(m.vlanId)}</td><td class="mono">${esc(m.mac)}</td>
        <td class="mono small">${esc(ipByMac[m.mac] || "")}</td><td class="small">${esc(m.flags)}</td><td class="num small">${idx(m.localIfIndex)}</td></tr>`);
    html = table(["Port", "VLAN", "MAC address", "IP (from ARP)", "Type", "ifIndex"], rows, "No MAC table entries.");
  } else {
    html = snap.raw.length ? snap.raw.map(r => `<details><summary class="mono">${esc(r.command)} <span class="help small">(${esc(r.table)}, ${r.output.split("\n").length} lines)</span></summary>
      <pre class="raw-output">${esc(r.output)}</pre></details>`).join("") : `<div class="empty">No commands were run.</div>`;
  }
  $("#tblBody").innerHTML = html;
}

// ---------------------------------------------------------------- config archive
const cfg = { switches: [], key: null, versions: [], to: null, from: null };

async function loadConfigs() {
  try { cfg.switches = await api("GET", "/api/configs"); renderConfigSwitches(); }
  catch (e) { toast(e.message, true); }
}
setInterval(() => { if ($("#tab-configs").classList.contains("active")) loadConfigs(); }, 10000);

function changeText(v) {
  if (v.previousId == null) return '<span class="help">first backup</span>';
  if (v.added + v.removed === 0) return '<span class="help">unchanged</span>';
  return `<span class="diff-add-text">+${v.added}</span> <span class="diff-del-text">−${v.removed}</span>`;
}

function renderConfigSwitches() {
  const q = $("#cfgFilter").value.trim().toLowerCase();
  const list = cfg.switches.filter(s => !q || [s.name, s.hostname, s.host].some(x => x.toLowerCase().includes(q)));
  $("#cfgCount").textContent = cfg.switches.length ? `(${cfg.switches.length})` : "";
  $("#cfgNone").hidden = cfg.switches.length > 0;
  const html = list.map(s => `
    <button type="button" class="type-item ${s.switch === cfg.key ? "active" : ""}" data-cfg-switch="${esc(s.switch)}">
      <span class="type-name">${esc(s.name || s.hostname || s.host)}</span>
      <span class="type-meta"><span class="mono">${esc(s.host)}</span> · ${s.versions} backup${s.versions === 1 ? "" : "s"}</span>
      <span class="type-meta">last ${esc(fmtDate(s.lastAt))}: ${changeText({ previousId: s.lastPreviousId, added: s.lastAdded, removed: s.lastRemoved })}</span>
      ${s.lastChangedAt ? `<span class="type-meta">last change ${esc(fmtDate(s.lastChangedAt))}</span>` : ""}
      ${s.template ? `<span class="type-meta">${s.template.compliant ? `<span class="tag ok">✓ ${esc(s.template.name)}</span>`
        : `<span class="tag warn" title="Newest backup against template '${esc(s.template.name)}'">${esc(s.template.name)}: ${esc(s.template.summary)}</span>`}</span>` : ""}
    </button>`).join("");
  const el = $("#cfgSwitches");
  if (el.dataset.html !== html) { el.innerHTML = html; el.dataset.html = html; }
  if (cfg.key && cfg.switches.some(s => s.switch === cfg.key)) refreshVersions();
}
$("#cfgFilter").addEventListener("input", renderConfigSwitches);
$("#cfgSwitches").addEventListener("click", e => {
  const b = e.target.closest("[data-cfg-switch]");
  if (b) openConfig(b.dataset.cfgSwitch);
});

async function openConfig(key, versionId) {
  cfg.key = key; cfg.to = versionId ?? null; cfg.from = null;
  $("#cfgSwitches").dataset.html = "";
  renderConfigSwitches();
  await refreshVersions(true);
}

async function refreshVersions(force = false) {
  const key = cfg.key;
  const versions = await api("GET", "/api/configs/versions?switch=" + encodeURIComponent(key)).catch(() => null);
  if (!versions || key !== cfg.key) return;
  const changed = JSON.stringify(versions.map(v => v.id)) !== JSON.stringify(cfg.versions.map(v => v.id));
  cfg.versions = versions;
  if (!changed && !force) return;
  const s = cfg.switches.find(x => x.switch === key);
  $("#cfgTitle").textContent = s ? `${s.name || s.hostname || s.host} (${s.host}): ${versions.length} backup${versions.length === 1 ? "" : "s"}` : key;
  $("#cfgVersions").hidden = false;
  if (cfg.to == null || !versions.some(v => v.id === cfg.to)) cfg.to = versions[0]?.id ?? null;
  renderVersionRows();
  if (cfg.to != null) showDiff();
}

function renderVersionRows() {
  $("#cfgVersions tbody").innerHTML = cfg.versions.map(v => `
    <tr data-cfg-version="${v.id}" class="${v.id === cfg.to ? "selected" : ""}">
      <td class="small">${esc(fmtDate(v.receivedAt))}</td>
      <td class="mono small">${esc(v.file)}</td>
      <td>${changeText(v)}</td>
      <td class="num small">${esc(fmtBytes(v.size))}</td>
      <td class="cmp-actions"><button type="button" class="link" data-cmp-add="${v.id}" data-base="1">baseline</button>
        <button type="button" class="link" data-cmp-add="${v.id}">+ compare</button></td>
    </tr>`).join("");
}
$("#cfgVersions tbody").addEventListener("click", e => {
  const tr = e.target.closest("[data-cfg-version]");
  if (!tr) return;
  cfg.to = Number(tr.dataset.cfgVersion);
  if (!isTpl(cfg.from)) cfg.from = null;
  renderVersionRows();
  showDiff();
});
$("#cfgFrom").addEventListener("change", () => {
  const val = $("#cfgFrom").value;
  cfg.from = isTpl(val) ? val : val ? Number(val) : null;
  showDiff();
});
$("#cfgFull").addEventListener("change", () => showDiff());

const isTpl = v => typeof v === "string" && v.startsWith("tpl:");
const tplCache = {};
/** A type's templates (cached for a few seconds, for the "compared with" list). */
async function typeTemplatesFor(type) {
  const c = tplCache[type];
  if (c && Date.now() - c.at < 5000) return c.list;
  const list = await api("GET", `/api/templates/${encodeURIComponent(type)}`).catch(() => []);
  tplCache[type] = { at: Date.now(), list };
  return list;
}

async function showDiff() {
  const to = cfg.to;
  const v = cfg.versions.find(x => x.id === to);
  if (!v) return;
  const q = `to=${to}` + (isTpl(cfg.from) ? `&templateName=${encodeURIComponent(cfg.from.slice(4))}` : cfg.from != null ? `&from=${cfg.from}` : "") +
    ($("#cfgFull").checked ? "&full=true" : "");
  let d;
  try { d = await api("GET", "/api/configs/diff?" + q); } catch (e) { toast(e.message, true); return; }
  if (to !== cfg.to) return;
  $("#cfgDiffCard").hidden = false;
  $("#cfgDiffTitle").textContent = `Backup of ${fmtDate(v.receivedAt)}`;
  const older = cfg.versions.filter(x => x.id !== to);
  const tpls = await typeTemplatesFor(v.type);
  const own = cfg.switches.find(x => x.switch === cfg.key)?.template?.name;
  $("#cfgFrom").innerHTML = `<option value="">${v.previousId != null ? "the previous backup" : "nothing (first backup)"}</option>` +
    tpls.map(t => `<option value="tpl:${esc(t.name)}" ${cfg.from === "tpl:" + t.name ? "selected" : ""}>template "${esc(t.name)}"` +
      `${t.name === own ? " (this switch's)" : t.isDefault ? " (default)" : ""}</option>`).join("") +
    older.map(x => `<option value="${x.id}" ${x.id === cfg.from ? "selected" : ""}>${esc(fmtDate(x.receivedAt))}</option>`).join("");
  $("#cfgDownload").href = `/api/configs/raw/${to}`;
  $("#cfgDiffNote").innerHTML = d.template
    ? `Compared with template <b>${esc(d.template.name)}</b> (<span class="mono">${esc(d.template.fileName)}</span>): ` +
      `<b class="${d.compliant ? "ok-text" : "warn-text"}">${esc(d.summary)}</b>. ` +
      `<span class="diff-del-text">−</span> lines are in the template but missing on the switch, ` +
      `<span class="diff-add-text">+</span> lines are on the switch only${d.template.extraOk ? " (allowed)" : ""}.` +
      (d.ignoredLines ? ` ${d.ignoredLines} switch line(s) matching <span class="mono">${esc(d.ignorePattern)}</span> are ignored.` : "")
    : (d.from ? `Compared with the backup of ${esc(fmtDate(d.from.receivedAt))}: ` : "Compared with nothing (first backup): ") +
    `<span class="diff-add-text">${d.added} added</span>, <span class="diff-del-text">${d.removed} removed</span>.` +
    (d.ignoredLines ? ` ${d.ignoredLines} line(s) matching <span class="mono">${esc(d.ignorePattern)}</span> are ignored.` : "");
  $("#cfgDiff").innerHTML = diffTableHtml(d.hunks, $("#cfgFull").checked);
}

/** A diff as a table: old and new line numbers, +/− marker, text; hunks separated by @@ rows unless showing everything. */
function diffTableHtml(hunks, full) {
  if (!hunks.length) return `<div class="empty">No differences.</div>`;
  return `<div class="diff"><table class="diff-table">` + hunks.map(h =>
    (full ? "" : `<tr class="diff-hunk"><td colspan="4">@@ old line ${h.oldStart}, new line ${h.newStart} @@</td></tr>`) +
    h.lines.map(l => {
      const cls = l.kind === "Added" ? "diff-add" : l.kind === "Removed" ? "diff-del" : "";
      const mark = l.kind === "Added" ? "+" : l.kind === "Removed" ? "−" : " ";
      return `<tr class="${cls}"><td class="ln">${l.old ?? ""}</td><td class="ln">${l.new ?? ""}</td><td class="mk">${mark}</td><td class="tx">${esc(l.text)}</td></tr>`;
    }).join("")).join("") + `</table></div>`;
}

// ---- compare one baseline with one or more configs (backups of any switch, or uploaded files)
const cmp = { base: null, targets: [] }; // items: { versionId } or { text, name }, each with a label

function cmpKey(i) { return i.versionId != null ? "v" + i.versionId : "f" + i.name + ":" + i.text.length; }
function cmpAdd(item, asBase = false) {
  const all = [cmp.base, ...cmp.targets].filter(Boolean);
  if (all.some(x => cmpKey(x) === cmpKey(item))) {
    if (asBase) cmpMakeBase(cmpKey(item));
    return;
  }
  if (asBase || !cmp.base) { if (cmp.base) cmp.targets.unshift(cmp.base); cmp.base = item; }
  else cmp.targets.push(item);
  renderCompare();
}
function cmpMakeBase(key) {
  const i = cmp.targets.findIndex(x => cmpKey(x) === key);
  if (i < 0) return;
  const [item] = cmp.targets.splice(i, 1);
  if (cmp.base) cmp.targets.unshift(cmp.base);
  cmp.base = item;
  renderCompare();
}
function cmpRemove(key) {
  if (cmp.base && cmpKey(cmp.base) === key) cmp.base = cmp.targets.shift() ?? null;
  else cmp.targets = cmp.targets.filter(x => cmpKey(x) !== key);
  renderCompare();
}
function chip(item, isBase) {
  return `<span class="chip ${isBase ? "base" : ""}" data-cmp-key="${esc(cmpKey(item))}" title="${isBase ? "Baseline" : "Click to make this the baseline"}">` +
    `${item.text != null ? "📄 " : ""}${esc(item.label)}<button type="button" class="chip-x" data-cmp-remove="${esc(cmpKey(item))}" title="Remove">×</button></span>`;
}
function renderCompare() {
  $("#cmpBase").innerHTML = cmp.base ? chip(cmp.base, true) : '<span class="help">none yet</span>';
  $("#cmpTargets").innerHTML = cmp.targets.length ? cmp.targets.map(t => chip(t, false)).join("") : '<span class="help">none yet</span>';
  $("#cmpRun").disabled = !cmp.base || cmp.targets.length === 0;
  $("#cmpHelp").hidden = !!cmp.base && cmp.targets.length > 0;
}
$("#cmpCard").addEventListener("click", e => {
  const x = e.target.closest("[data-cmp-remove]");
  if (x) { cmpRemove(x.dataset.cmpRemove); return; }
  const c = e.target.closest(".chip:not(.base)");
  if (c) cmpMakeBase(c.dataset.cmpKey);
});
$("#cmpClear").addEventListener("click", () => { cmp.base = null; cmp.targets = []; $("#cmpResults").innerHTML = ""; renderCompare(); });
$("#cmpFiles").addEventListener("change", async e => {
  for (const f of [...e.target.files]) {
    if (f.size > 5 * 1024 * 1024) { toast(`${f.name} is over 5 MB`, true); continue; }
    cmpAdd({ text: await f.text(), name: f.name, label: f.name });
  }
  e.target.value = "";
});
$("#cmpAllShown").addEventListener("click", async () => {
  const q = $("#cfgFilter").value.trim().toLowerCase();
  const shown = cfg.switches.filter(s => !q || [s.name, s.hostname, s.host].some(x => x.toLowerCase().includes(q)));
  for (const s of shown) {
    const v = (await api("GET", "/api/configs/versions?switch=" + encodeURIComponent(s.switch)).catch(() => []))[0];
    if (v) cmpAdd({ versionId: v.id, label: `${s.name || s.host} (latest, ${fmtShort(v.receivedAt)})` });
  }
  toast(`Added the latest backup of ${shown.length} switch${shown.length === 1 ? "" : "es"}`);
});
$("#cfgVersions tbody").addEventListener("click", e => {
  const b = e.target.closest("[data-cmp-add]");
  if (!b) return;
  e.stopImmediatePropagation(); // don't also open this backup's diff
  const v = cfg.versions.find(x => x.id === Number(b.dataset.cmpAdd));
  const s = cfg.switches.find(x => x.switch === cfg.key);
  if (v) cmpAdd({ versionId: v.id, label: `${s?.name || v.name} (${fmtShort(v.receivedAt)})` }, b.dataset.base === "1");
}, true);

$("#cmpRun").addEventListener("click", async () => {
  const src = i => i.versionId != null ? { versionId: i.versionId } : { text: i.text, name: i.name };
  const btn = $("#cmpRun");
  btn.disabled = true; btn.textContent = "Comparing…";
  try {
    const r = await api("POST", "/api/configs/compare", {
      baseline: src(cmp.base), targets: cmp.targets.map(src), ignore: $("#cmpIgnore").value, full: $("#cmpFull").checked,
    });
    const open = r.results.length <= 3;
    $("#cmpResults").innerHTML =
      `<p class="help small">Each config compared with <b>${esc(r.baseline.label)}</b>: <span class="diff-del-text">−</span> lines are only in the baseline,
       <span class="diff-add-text">+</span> lines only in the other config.${r.baseline.ignoredLines ? ` ${r.baseline.ignoredLines} baseline line(s) ignored.` : ""}</p>` +
      r.results.map(x => x.error
        ? `<div class="cmp-result"><div class="cmp-head"><b>${esc(x.label)}</b> <span class="error">${esc(x.error)}</span></div></div>`
        : `<details class="cmp-result" ${open && !x.identical ? "open" : ""}>
             <summary class="cmp-head"><b>${esc(x.label)}</b>
               ${x.identical ? '<span class="tag ok">identical</span>' : `<span class="diff-add-text">+${x.added}</span> <span class="diff-del-text">−${x.removed}</span>`}
               ${x.ignoredLines ? `<span class="help small">${x.ignoredLines} line(s) ignored</span>` : ""}</summary>
             ${x.identical && !$("#cmpFull").checked ? "" : diffTableHtml(x.hunks, $("#cmpFull").checked)}
           </details>`).join("");
  } catch (e) { toast(e.message, true); }
  finally { btn.textContent = "Compare"; renderCompare(); }
});
renderCompare();

// ---------------------------------------------------------------- switch list
$("#applyListBtn").addEventListener("click", async () => {
  try {
    const r = await api("PUT", "/api/list", { text: $("#listText").value });
    $("#listErrors").textContent = r.listErrors;
    toast("List applied");
  } catch (e) { toast(e.message, true); }
});
$("#listFile").addEventListener("change", async e => {
  const f = e.target.files[0];
  if (!f) return;
  $("#listText").value = await f.text();
  e.target.value = "";
  $("#applyListBtn").click();
});

// ---------------------------------------------------------------- settings forms
const GENERAL = [
  { h: "Built-in TFTP server" },
  { k: "tftpEnabled", label: "Enable built-in TFTP server", t: "bool" },
  { k: "tftpPort", label: "UDP port", t: "int", hint: "Switches use port 69. Ports below 1024 need admin/root rights." },
  { k: "tftpRootFolder", label: "Firmware folder (served)", t: "text" },
  { k: "tftpBackupFolder", label: "Backup folder (uploads)", t: "text", hint: "Uploaded configs are stored here and are never served back over TFTP." },
  { k: "tftpAllowUploadsFromAnyHost", label: "Accept uploads from any host", t: "bool", hint: "Off: only switches in the current run may upload." },
  { k: "tftpServer", label: "TFTP address given to switches", t: "text", ph: "automatic: this server's address on the route to each switch",
    hint: "Set this if the switches must use a different address, or to use an external TFTP server." },
  { k: "tftpRetransmitSeconds", label: "Longest wait before resending (seconds)", t: "int",
    hint: "Unacknowledged blocks are resent after about two round trips (measured per transfer); each resend of the same block waits twice as long, up to this. A switch that negotiates its own timeout sets this limit instead." },
  { k: "tftpRetries", label: "Resends of one block before giving up", t: "int", hint: "Raise it for links that drop packets or go quiet for a while." },
  { k: "tftpMaxBlockSize", label: "Maximum block size (bytes)", t: "int",
    hint: "512-1468. Lower it (e.g. 1200) if downloads stall over a VPN or a link with a small MTU." },
  { h: "Run" },
  { k: "maxConcurrentSubnets", label: "Subnets at a time", t: "int" },
  { k: "subnetPrefixLength", label: "Subnet prefix length (when not in list)", t: "int" },
  { k: "logFolder", label: "Log folder", t: "text" },
  { h: "Timeouts" },
  { k: "sshConnectTimeoutSeconds", label: "SSH connect timeout (seconds)", t: "int",
    hint: "Per attempt. The wait for the CLI prompt after login is twice this (at least 45s)." },
  { k: "connectAttempts", label: "Connect attempts", t: "int", hint: "Wrong passwords are never retried." },
  { k: "commandTimeoutSeconds", label: "Command timeout (seconds)", t: "int", hint: "Includes the configuration backup over TFTP." },
  { k: "upgradeTimeoutMinutes", label: "Firmware download/upgrade timeout (minutes)", t: "int",
    hint: "With the built-in TFTP server the clock is paused while the download is moving data, so this only needs to cover stalls, validation and the start of the reboot." },
  { k: "rebootInitialWaitSeconds", label: "Wait after reboot before polling (seconds)", t: "int" },
  { k: "rebootTimeoutMinutes", label: "Reboot timeout (minutes)", t: "int" },
  { h: "Steps" },
  { k: "doBackup", label: "Back up the configuration", t: "bool" },
  { k: "doPreCommands", label: "Run pre-update commands", t: "bool" },
  { k: "abortOnPreCommandError", label: "Abort the switch if a pre-update command reports an error", t: "bool", indent: true },
  { k: "doUpgrade", label: "Upgrade firmware", t: "bool" },
  { k: "skipIfOnTargetVersion", label: "Skip switches already on the target version", t: "bool", indent: true,
    hint: "Checked right after connecting. Skipped switches get a backup but no pre/post-update commands." },
  { k: "doPostCommands", label: "Run post-update commands", t: "bool" },
];

const PROFILE = [
  { tab: "general" },
  { h: "Type" },
  { k: "displayName", label: "Name", t: "text" },
  { k: "key", label: "Key (used in the switch list)", t: "text", mono: true, hint: "Lower-case letters, digits, - and _. Also the {type} placeholder." },
  { k: "aliases", label: "Other names accepted in the list", t: "text", mono: true, ph: "comma separated, e.g. aruba, 2930f" },
  { h: "Login and firmware" },
  { k: "username", label: "Username", t: "text" },
  { cred: true },
  { k: "port", label: "SSH port", t: "int" },
  { k: "firmwareFile", label: "Firmware file (default)", t: "text", list: "firmwareFiles", mono: true,
    hint: "File in the TFTP firmware folder. Can be overridden per switch in the list." },
  { k: "targetVersion", label: "Target version (fallback)", t: "text", mono: true, ph: "optional, e.g. v7.4.3 or 3.3.0.16",
    hint: "Prefer setting the version on the Firmware tab, per image; this is used only for images without one. Checked before the pre-update commands (skip) and after the reboot (verify)." },
  { k: "backupFileName", label: "Backup file name", t: "text", mono: true },
  { h: "Recognising the switch" },
  { k: "identifyCommand", label: "Identify command", t: "text", mono: true },
  { k: "identifyPattern", label: "Identify regex", t: "text", mono: true,
    hint: "Must match the identify output. Checks the listed type, and detects the type of 'auto' switches. The first (group) is shown as the model." },
  { k: "hostnamePattern", label: "Hostname regex", t: "text", mono: true, hint: "Applied to the identify output; falls back to the CLI prompt." },
  { k: "versionCommand", label: "Version command", t: "text", mono: true },
  { k: "versionPattern", label: "Version regex", t: "text", mono: true, hint: "The first (group) is the version." },
  { k: "switchVariables", label: "Placeholders read from the switch", t: "area",
    hint: "One per line: name: command => regex. The first (group) becomes {name} in commands, e.g. inactiveimage: show bootvar => (image-\\d)\\s.*Not active. A command that needs one that couldn't be read fails instead of running." },
  { tab: "commands" },
  { help: "Placeholders: {tftp} {firmware} {backupfile} {name} {hostname} {host} {date} {time} {type}, plus the placeholders read from the switch (General). One command per line; # lines are ignored." },
  { h: "Pre-update commands" },
  { k: "preUpdateCommands", label: "Run after the backup, before the firmware download (with staging: in the Activate run, right before the reboot). One per line; # lines are ignored.", t: "area", wide: true },
  { h: "Post-update commands" },
  { k: "postUpdateCommands", label: "Run after the switch is back on the new firmware (or after the pre-update commands when not upgrading).", t: "area", wide: true },
  { h: "Staged deployment" },
  { help: "Fill in both to let this type stage firmware: a Stage only run downloads and installs it without rebooting, an Activate staged run reboots into it later. Leave empty if the switch can't install an image without rebooting." },
  { k: "stageCommands", label: "Stage commands", t: "area", hint: "Download and install the image, no reboot (e.g. CBS: boot system tftp://{tftp}/{firmware})." },
  { k: "activateCommands", label: "Activate commands", t: "area", hint: "The last command must make the switch reboot (e.g. CBS: reload)." },
  { h: "Password change" },
  { help: "Used when a New password is set (General). A switch that still accepts the old password gets the change commands, then a second login with the new password must work. Placeholders: {username} (the login) and {newpassword}; the password is masked in the logs." },
  { k: "changePasswordCommands", label: "Change password commands", t: "area", hint: "E.g. CBS: configure terminal / username {username} password {newpassword} privilege 15 / end." },
  { k: "afterPasswordChangeCommands", label: "After a password change", t: "area", hint: "Also run when the switch asked for a new password at login, e.g. copy running-config startup-config." },
  { h: "Session, backup and full update" },
  { k: "sessionInitCommands", label: "Session init commands", t: "area", hint: "Run after every login, e.g. to turn off paging." },
  { k: "backupCommands", label: "Backup commands", t: "area" },
  { k: "upgradeCommands", label: "Upgrade commands (full update)", t: "area", hint: "The last command must make the switch reboot." },
  { h: "Prompts and errors" },
  { k: "confirmResponse", label: "Answer to (y/n) questions", t: "text", mono: true },
  { k: "promptAnswers", label: "Answers to specific prompts", t: "area",
    hint: "One per line: regex => answer, checked before the (y/n) answer above. {enter} sends Enter. E.g. reboot now\\? *\\(y/n\\) => n{enter}" },
  { k: "errorPattern", label: "Error regex", t: "text", mono: true, hint: "Output matching this counts as a failed command." },
  { tab: "tables" },
  { help: "Collected when Tables is ticked on the Run tab, and stored as net-loom's records (Tables tab; Export for net-loom). Each table: a command, and a regex with named groups matched over its output — every match is a row. Leave a command empty to skip that table." },
  { h: "Port ifIndex (optional)" },
  { k: "ifIndexCommand", label: "Command", t: "text", mono: true, hint: "Gives each port its ifIndex, so rows match net-loom's interfaces." },
  { k: "ifIndexPattern", label: "Regex", t: "text", mono: true, hint: "Groups: port, index. Without index, ports are numbered 1, 2, … in order (FortiSwitch port summary)." },
  { h: "LLDP neighbors" },
  { k: "lldpCommand", label: "Command", t: "text", mono: true },
  { k: "lldpPattern", label: "Regex", t: "text", mono: true, hint: "Groups: port (local, required), chassis, portid, portdesc, sysname, mgmtip. A row needs chassis or sysname." },
  { k: "lldpSeparator", label: "Block separator", t: "text", mono: true, hint: "Optional regex splitting the output into one block per neighbor; the regex is then matched once per block (e.g. FortiSwitch: _{15,})." },
  { h: "ARP table" },
  { k: "arpCommand", label: "Command", t: "text", mono: true },
  { k: "arpPattern", label: "Regex", t: "text", mono: true, hint: "Groups: ip, mac (required), port, vlan." },
  { h: "MAC address table" },
  { k: "macTableCommand", label: "Command", t: "text", mono: true },
  { k: "macTablePattern", label: "Regex", t: "text", mono: true, hint: "Groups: mac (required), vlan, port, flags (dynamic → learned, static → static)." },
  { tab: "templates" },
  { h: "Comparing configs" },
  { k: "configIgnorePattern", label: "Ignore in config diffs (regex)", t: "text", mono: true,
    hint: "Config lines matching this are left out of every comparison (backups and templates), e.g. a counter that changes on every save (FortiSwitch: ^#conf_file_ver=). Saved with Save settings." },
  { templates: true },
];

function fieldHtml(f, prefix) {
  if (f.h) return `<h3>${esc(f.h)}</h3>`;
  if (f.help) return `<p class="help">${esc(f.help)}</p>`;
  const id = prefix + f.k;
  const cls = f.mono ? "mono" : "";
  const hint = f.hint ? `<div class="hint">${esc(f.hint)}</div>` : "";
  if (f.t === "bool")
    return `<div class="row check ${f.indent ? "indent" : ""}"><label for="${id}">${esc(f.label)}</label>` +
           `<div><input type="checkbox" id="${id}" data-k="${f.k}"></div>${hint}</div>`;
  if (f.wide)
    return `<p class="help">${esc(f.label)}</p><textarea id="${id}" data-k="${f.k}" class="mono" style="width:100%;min-height:90px" spellcheck="false"></textarea>`;
  const input = f.t === "area"
    ? `<textarea id="${id}" data-k="${f.k}" class="mono" spellcheck="false"></textarea>`
    : `<input type="${f.t === "int" ? "number" : "text"}" id="${id}" data-k="${f.k}" class="${cls}" ${f.list ? `list="${f.list}"` : ""} placeholder="${esc(f.ph || "")}">`;
  return `<div class="row"><label for="${id}">${esc(f.label)}</label>${input}${hint}</div>`;
}

// ---------------------------------------------------------------- switch types
// draftTypes holds the types being edited (unsaved changes survive switching between types);
// the form shows draftTypes[curType]. Save sends all of them with the other settings.
let draftTypes = [];
let curType = 0;
let curSubtab = "general";
let templates = [];

function typeFormHtml() {
  let html = `<div class="form">`, inTab = false;
  for (const f of PROFILE) {
    if (f.tab) {
      html += (inTab ? `</div>` : "") + `<div class="subtab" data-subtab="${f.tab}" ${f.tab === curSubtab ? "" : "hidden"}>`;
      inTab = true;
      continue;
    }
    if (f.templates) { html += `<h3>Templates</h3><div id="tplList"></div>`; continue; }
    if (f.cred) {
      html += `<div class="row"><label>Password</label><div style="display:flex;gap:8px;align-items:center">
        <input type="password" id="pw-type" autocomplete="off" placeholder="new password" style="flex:1">
        <label class="inline" title="Save it encrypted on this server, so it survives restarts"><input type="checkbox" id="pw-remember"> Remember</label>
        <button type="button" id="setPwBtn">Set</button>
        <button type="button" id="forgetPwBtn" title="Clear the password from memory and from the saved passwords">Forget</button></div>
        <div class="hint"><span class="cred-state" id="cred-type"></span></div></div>
        <div class="row"><label>New password</label><div style="display:flex;gap:8px;align-items:center">
        <input type="password" id="newpw-type" autocomplete="off" placeholder="for expired passwords" style="flex:1">
        <label class="inline" title="Save it encrypted on this server, so it survives restarts"><input type="checkbox" id="newpw-remember"> Remember</label>
        <button type="button" id="setNewPwBtn">Set</button>
        <button type="button" id="forgetNewPwBtn" title="Clear the new password">Forget</button>
        <button type="button" id="promoteNewPwBtn" title="Once every switch has it: make the new password the password">Make it the password</button></div>
        <div class="hint">Switches are logged in to with this one first, then with the password. A switch that still takes the
          old password is changed to this one (Commands → Password change); one that says its password expired gets it too.
          <span class="cred-state" id="newcred-type"></span></div></div>`;
      continue;
    }
    html += fieldHtml(f, "t-");
  }
  if (inTab) html += `</div>`;
  html += `<div class="toolbar" style="margin-top:18px"><button type="button" class="primary save-settings">Save settings</button>
           <button type="button" id="defaultsBtn">Restore default commands and patterns</button>
           <span class="sep"></span>
           <button type="button" id="deleteTypeBtn" class="danger">Delete type…</button></div></div>`;
  return html;
}

function buildForms() {
  $("#generalForm").innerHTML = GENERAL.map(f => fieldHtml(f, "g-")).join("");
  $("#typeForm").innerHTML = typeFormHtml();
}

function fillFields(root, obj) {
  $$("[data-k]", root).forEach(el => {
    const v = obj[el.dataset.k];
    if (el.type === "checkbox") el.checked = !!v;
    else el.value = v ?? "";
  });
}
function readFields(root, obj) {
  $$("[data-k]", root).forEach(el => {
    const k = el.dataset.k;
    obj[k] = el.type === "checkbox" ? el.checked : el.type === "number" ? Number(el.value) : el.value;
  });
}

function fillForms() {
  fillFields($("#generalForm"), settings);
  draftTypes = structuredClone(settings.types);
  curType = Math.min(curType, draftTypes.length - 1);
  showType(curType, false);
  $("#subnetsInput").value = settings.maxConcurrentSubnets;
  $$("[data-quick]").forEach(el => el.type === "checkbox" ? (el.checked = !!settings[el.dataset.quick]) : (el.value = settings[el.dataset.quick]));
  if (document.activeElement !== $("#listText")) $("#listText").value = settings.switchListText;
  $("#typeKeys").textContent = settings.types.map(t => t.key).join(", ");
  if (state) render();
}

function storeCurrentType() {
  if (draftTypes[curType]) readFields($("#typeForm"), draftTypes[curType]);
}

function showType(i, store = true) {
  if (store) storeCurrentType();
  curType = Math.max(0, Math.min(i, draftTypes.length - 1));
  const t = draftTypes[curType];
  if (!t) return;
  fillFields($("#typeForm"), t);
  $("#defaultsBtn").hidden = !templates.some(x => x.key === t.key);
  $("#exportType").href = "/api/types/export?key=" + encodeURIComponent(t.key);
  $("#exportType").setAttribute("download", "");
  $("#deleteTypeBtn").disabled = draftTypes.length < 2;
  $("#testResult").innerHTML = "";
  $("#cred-type").dataset.saved = ""; // re-sync the Remember box for this type
  renderTypeNav();
  renderCredentialState();
  if (curSubtab === "templates") loadTypeTemplates();
}

// ---- subtabs: General / Commands / Templates
function showSubtab(name) {
  curSubtab = name;
  $$("#typeSubtabs button").forEach(b => b.classList.toggle("active", b.dataset.subtab === name));
  $$("#typeForm .subtab").forEach(d => (d.hidden = d.dataset.subtab !== name));
  $("#testCard").hidden = name !== "general";
  if (name === "templates") loadTypeTemplates();
}
$("#typeSubtabs").addEventListener("click", e => { const b = e.target.closest("[data-subtab]"); if (b) showSubtab(b.dataset.subtab); });

// ---- named config templates of the selected type (one is the default)
let typeTpls = [];

async function loadTypeTemplates() {
  const t = draftTypes[curType];
  if (!t) return;
  if (!settings.types.some(x => x.key === t.key)) { $("#tplList").innerHTML = `<p class="help">Save the new type first.</p>`; return; }
  let list;
  try { list = await api("GET", `/api/templates/${encodeURIComponent(t.key)}`); } catch (e) { toast(e.message, true); return; }
  if (draftTypes[curType]?.key !== t.key) return;
  typeTpls = list;
  delete tplCache[t.key];
  const box = $("#tplList");
  if (box.contains(document.activeElement) && document.activeElement.matches("input[type=text]")) return; // typing
  box.innerHTML = `
    <p class="help small">Reference configurations for ${esc(t.displayName || t.key)}. Each switch's newest backup is checked against its template:
      the one named in the switch list's 6th column (<span class="mono">host, type, name, firmware, subnet, <b>template</b></span>), otherwise the
      <b>default</b>. In a template, <span class="mono">{hostname}</span>, <span class="mono">{name}</span>, <span class="mono">{host}</span> and
      <span class="mono">{model}</span> are filled in per switch and <span class="mono">{*}</span> matches any text (e.g. <span class="mono">&nbsp;ip address {*}</span>).</p>
    <div class="toolbar"><label class="button primary">Add template…<input type="file" data-tpl-new hidden></label></div>` +
    (list.length === 0 ? `<p class="empty">No templates yet.</p>` : `
    <table class="grid compact" id="tplTable">
      <thead><tr><th>Name</th><th>File</th><th>Switches</th><th>Ignore lines matching</th>
        <th title="Lines on the switch that the template doesn't have don't count as a difference">Extra lines OK</th><th></th></tr></thead>
      <tbody>${list.map(x => `
        <tr data-tpl="${esc(x.name)}">
          <td><b>${esc(x.name)}</b> ${x.isDefault ? '<span class="tag ok">default</span>'
            : '<button type="button" class="link" data-tpl-default>make default</button>'}</td>
          <td class="small"><span class="mono">${esc(x.fileName)}</span><div class="help">${x.lines} lines · ${esc(fmtShort(x.updatedAt))}</div></td>
          <td class="small">${x.checked ? `<span class="${x.compliant === x.checked ? "ok-text" : "warn-text"}">${x.compliant} of ${x.checked} match</span>`
              : '<span class="help">no backups checked</span>'}
            <div class="help">${x.isDefault ? "default for unassigned switches" : ""}${x.listed ? `${x.isDefault ? "; " : ""}named for ${x.listed} in the list` : ""}</div></td>
          <td><input type="text" class="mono" data-tpl-ignore value="${esc(x.ignore)}" placeholder="e.g. ^ntp|^snmp-server"></td>
          <td><input type="checkbox" data-tpl-extra ${x.extraOk ? "checked" : ""}></td>
          <td class="fw-actions">
            <label class="button">Replace…<input type="file" data-tpl-file hidden></label>
            <button type="button" data-tpl-rename>Rename…</button>
            <a class="button" href="/api/templates/${encodeURIComponent(t.key)}/${encodeURIComponent(x.name)}/raw" download>Download</a>
            <button type="button" class="danger" data-tpl-delete>Delete</button>
          </td>
        </tr>`).join("")}</tbody>
    </table>`);
}

async function putTemplate(name, changes, okText) {
  const t = draftTypes[curType];
  const cur = typeTpls.find(x => x.name === name);
  const body = { content: null, ignore: cur?.ignore ?? "", extraOk: !!cur?.extraOk, isDefault: !!cur?.isDefault, ...changes };
  try {
    await api("PUT", `/api/templates/${encodeURIComponent(t.key)}/${encodeURIComponent(name)}`, body);
    if (okText) toast(okText);
  } catch (e) { toast(e.message, true); }
  await loadTypeTemplates();
}

$("#typeForm").addEventListener("change", async e => {
  if (e.target.matches("[data-tpl-new]")) {
    const f = e.target.files[0];
    e.target.value = "";
    if (!f) return;
    if (f.size > 4 * 1024 * 1024) { toast(`${f.name} is over 4 MB`, true); return; }
    const name = prompt("Name for this template (e.g. access, core):", f.name.replace(/\.[^.]+$/, ""));
    if (!name) return;
    if (typeTpls.some(x => x.name.toLowerCase() === name.trim().toLowerCase()) && !confirm(`Replace the template "${name}"?`)) return;
    await putTemplate(name.trim(), { fileName: f.name, content: await f.text() }, `Template "${name.trim()}" added`);
    return;
  }
  const tr = e.target.closest("tr[data-tpl]");
  if (!tr) return;
  const name = tr.dataset.tpl;
  if (e.target.matches("[data-tpl-file]")) {
    const f = e.target.files[0];
    e.target.value = "";
    if (f) await putTemplate(name, { fileName: f.name, content: await f.text() }, `Template "${name}" replaced with ${f.name}`);
  } else if (e.target.matches("[data-tpl-ignore]")) {
    await putTemplate(name, { ignore: e.target.value }, "Template saved");
  } else if (e.target.matches("[data-tpl-extra]")) {
    await putTemplate(name, { extraOk: e.target.checked }, "Template saved");
  }
});
$("#typeForm").addEventListener("keydown", e => { if (e.key === "Enter" && e.target.matches("[data-tpl-ignore]")) { e.preventDefault(); e.target.blur(); } });
$("#typeForm").addEventListener("click", async e => {
  const tr = e.target.closest("tr[data-tpl]");
  if (!tr) return;
  const name = tr.dataset.tpl, t = draftTypes[curType];
  if (e.target.matches("[data-tpl-default]")) {
    await putTemplate(name, { isDefault: true }, `"${name}" is now the default template`);
  } else if (e.target.matches("[data-tpl-rename]")) {
    const n = prompt(`New name for the template "${name}":`, name);
    if (!n || n.trim() === name) return;
    await putTemplate(name, { newName: n.trim() }, `Renamed to "${n.trim()}". Switches that name "${name}" in the list need the new name.`);
  } else if (e.target.matches("[data-tpl-delete]")) {
    const x = typeTpls.find(y => y.name === name);
    if (!confirm(`Delete the template "${name}"?` + (x?.isDefault && typeTpls.length > 1 ? "\n\nAnother template becomes the default." : "") +
                 (x?.listed ? `\n\n${x.listed} switch(es) in the list name it.` : ""))) return;
    try { await api("DELETE", `/api/templates/${encodeURIComponent(t.key)}/${encodeURIComponent(name)}`); toast(`Template "${name}" deleted`); }
    catch (err) { toast(err.message, true); }
    await loadTypeTemplates();
  }
});

function renderTypeNav() {
  const saved = settings?.types ?? [];
  const html = draftTypes.map((t, i) => {
    const live = state?.types.find(x => x.key === t.key);
    const isNew = !saved.some(x => x.key === t.key);
    const stage = (t.stageCommands || "").trim() && (t.activateCommands || "").trim();
    return `<button type="button" class="type-item ${i === curType ? "active" : ""}" data-type-index="${i}">
      <span class="type-name">${esc(t.displayName || t.key)}${isNew ? ' <span class="tag warn">unsaved</span>' : ""}</span>
      <span class="type-meta"><span class="mono">${esc(t.key)}</span>
        ${t.identifyCommand && t.identifyPattern ? '<span class="tag" title="Can be detected for auto switches">detect</span>' : '<span class="tag warn" title="No identify command/regex: not checked, not detectable">no identify</span>'}
        ${stage ? '<span class="tag" title="Supports staged deployment">stage</span>' : ""}
        ${live?.passwordSaved ? '<span class="tag ok" title="Password saved on this server">pw saved</span>'
          : live?.passwordSet ? '<span class="tag ok" title="Password set for this session">pw</span>' : ""}</span>
    </button>`;
  }).join("");
  const list = $("#typeList");
  if (list.dataset.html !== html) { list.innerHTML = html; list.dataset.html = html; }
}

$("#typeList").addEventListener("click", e => {
  const b = e.target.closest("[data-type-index]");
  if (b) showType(Number(b.dataset.typeIndex));
});

function moveType(delta) {
  storeCurrentType();
  const j = curType + delta;
  if (j < 0 || j >= draftTypes.length) return;
  [draftTypes[curType], draftTypes[j]] = [draftTypes[j], draftTypes[curType]];
  curType = j;
  saveSettings(readForms(true), true);
}
$("#moveTypeUp").addEventListener("click", () => moveType(-1));
$("#moveTypeDown").addEventListener("click", () => moveType(1));

// ---- new type
$("#newTypeBtn").addEventListener("click", () => {
  storeCurrentType();
  const opts = [`<option value="blank">Blank</option>`]
    .concat(draftTypes.map((t, i) => `<option value="copy:${i}">Copy of ${esc(t.displayName || t.key)}</option>`))
    .concat(templates.map((t, i) => `<option value="tpl:${i}">Built-in ${esc(t.displayName)} defaults</option>`));
  $("#ntFrom").innerHTML = opts.join("");
  $("#ntName").value = ""; $("#ntKey").value = ""; delete $("#ntKey").dataset.touched;
  $("#newTypeDialog").showModal();
  $("#ntName").focus();
});
$("#ntName").addEventListener("input", () => {
  if (!$("#ntKey").dataset.touched)
    $("#ntKey").value = $("#ntName").value.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-+|-+$/g, "").slice(0, 32);
});
$("#ntKey").addEventListener("input", () => ($("#ntKey").dataset.touched = "1"));
$("#ntCancel").addEventListener("click", () => $("#newTypeDialog").close());
$("#newTypeForm").addEventListener("submit", e => {
  e.preventDefault();
  const key = $("#ntKey").value.trim().toLowerCase();
  if (draftTypes.some(t => t.key === key)) { toast(`The key '${key}' is already used`, true); return; }
  const from = $("#ntFrom").value;
  let t;
  if (from.startsWith("copy:")) t = structuredClone(draftTypes[Number(from.slice(5))]);
  else if (from.startsWith("tpl:")) t = structuredClone(templates[Number(from.slice(4))]);
  else t = structuredClone(templates[0]);
  if (from === "blank") {
    for (const k of Object.keys(t)) if (typeof t[k] === "string") t[k] = "";
    t.username = "admin"; t.port = 22; t.confirmResponse = "y";
    t.backupFileName = "{hostname}_{date}_{time}.cfg";
    t.hostnamePattern = String.raw`(?im)^\s*(?:Hostname|System Name)\s*:\s*(\S+)`;
    t.errorPattern = String.raw`(?i)(\bfail(ed|ure)?\b|\berror\b|invalid|unrecognized|unknown command)`;
  }
  t.key = key;
  t.displayName = $("#ntName").value.trim();
  t.aliases = "";
  draftTypes.push(t);
  $("#newTypeDialog").close();
  saveSettings(readForms(true), true).then(ok => {
    if (!ok) return;
    showType(settings.types.findIndex(x => x.key === key), false);
    toast(`Created ${t.displayName}. Set its commands, then use Test on a switch.`);
  });
});

// ---- import / export (export is a plain download link)
$("#importTypes").addEventListener("change", async e => {
  const files = [...e.target.files];
  e.target.value = "";
  for (const f of files) await importTypes(f.name, await f.text());
});

async function importTypes(fileName, text, replace = false) {
  try {
    const r = await api("POST", "/api/types/import" + (replace ? "?replace=true" : ""), text);
    settings = r.settings;
    fillForms();
    const parts = [];
    if (r.added.length) parts.push("added " + r.added.join(", "));
    if (r.replaced.length) parts.push("replaced " + r.replaced.join(", "));
    toast(`${fileName}: ${parts.join("; ")}` + (r.notes.length ? ". " + r.notes.join(". ") : ""));
    const last = r.added.at(-1) ?? r.replaced.at(-1);
    const i = settings.types.findIndex(t => (t.displayName || t.key) === last);
    if (i >= 0) showType(i, false);
  } catch (err) {
    if (err.status === 409 && err.data?.conflicts && !replace) {
      if (confirm(`${fileName}: these switch types already exist and will be overwritten (passwords are kept):\n\n` +
                  err.data.conflicts.join("\n") + "\n\nReplace them?"))
        return importTypes(fileName, text, true);
    } else toast(`${fileName}: ${err.message}`, true);
  }
}

// ---- delete
document.addEventListener("click", e => {
  if (e.target.id !== "deleteTypeBtn") return;
  const t = draftTypes[curType];
  const used = state.switches.filter(s => s.type === t.key && !s.autoDetect).length;
  if (!confirm(`Delete the switch type ${t.displayName || t.key}?` +
               (used ? `\n\n${used} switch${used > 1 ? "es" : ""} in the list use it and will show as errors until you change the list.` : ""))) return;
  storeCurrentType();
  draftTypes.splice(curType, 1);
  curType = Math.max(0, curType - 1);
  saveSettings(readForms(true)).then(ok => ok && toast("Type deleted"));
});

// ---- test on a switch
$("#testBtn").addEventListener("click", async () => {
  storeCurrentType();
  const host = $("#testHost").value.trim();
  if (!host) { toast("Enter the switch address", true); return; }
  const btn = $("#testBtn");
  btn.disabled = true; btn.textContent = "Testing…";
  $("#testResult").innerHTML = `<p class="help">Connecting to ${esc(host)}…</p>`;
  try {
    const r = await api("POST", "/api/types/test", { profile: draftTypes[curType], host, password: $("#testPassword").value });
    $("#testResult").innerHTML = testResultHtml(r);
  } catch (e) {
    $("#testResult").innerHTML = `<p class="error">${esc(e.message)}</p>`;
  } finally {
    btn.disabled = false; btn.textContent = "Test";
  }
});

function testResultHtml(r) {
  const rows = r.checks.map(c => `<tr>
      <td>${c.matched ? '<span class="ok-text">✓</span>' : '<span class="error">✗</span>'} ${esc(c.label)}</td>
      <td class="mono small">${esc(c.command)}</td>
      <td class="mono small">${c.matched ? esc(c.value) : ""}${c.error ? `<span class="${c.matched ? "help" : "error"}">${c.matched ? " " : ""}${esc(c.error)}</span>` : ""}</td>
    </tr>`).join("");
  const identifyOk = r.checks[0]?.matched;
  return `
    <p>${r.loggedIn ? `<span class="ok-text">✓</span> Logged in${r.prompt ? `, prompt <span class="mono">${esc(r.prompt)}</span>` : ""}` : '<span class="error">✗ Login failed</span>'}
       ${r.error ? `<span class="error">${esc(r.error)}</span>` : ""}</p>
    ${rows ? `<table class="grid compact"><thead><tr><th>Check</th><th>Command</th><th>Found</th></tr></thead><tbody>${rows}</tbody></table>` : ""}
    ${r.otherTypesMatching.length ? `<p class="${identifyOk ? "warn-text" : "help"}">Other types whose identify regex also matches this switch: ${esc(r.otherTypesMatching.join(", "))}.
       ${identifyOk ? "For auto switches the type higher in the list wins; make the regexes more specific if that is wrong." : ""}</p>` : ""}
    <details><summary class="help">SSH transcript</summary><pre class="log test-log">${esc(r.transcript)}</pre></details>`;
}

function readForms(typesAlreadyStored = false) {
  if (!typesAlreadyStored) storeCurrentType();
  const s = structuredClone(settings);
  readFields($("#generalForm"), s);
  s.types = structuredClone(draftTypes);
  return s;
}

async function loadSettings() {
  [settings, templates] = await Promise.all([api("GET", "/api/settings"), api("GET", "/api/types/templates")]);
  fillForms();
}

async function saveSettings(s, quiet = false) {
  try {
    settings = await api("PUT", "/api/settings", s);
    fillForms();
    if (!quiet) toast("Settings saved");
    return true;
  } catch (e) {
    toast(e.message, true);
    return false;
  }
}

document.addEventListener("click", async e => {
  if (e.target.closest(".save-settings")) saveSettings(readForms());
  if (e.target.id === "defaultsBtn") {
    const t = draftTypes[curType];
    try { settings = await api("POST", `/api/types/${encodeURIComponent(t.key)}/defaults`); fillForms(); toast("Defaults restored"); }
    catch (err) { toast(err.message, true); }
  }
  if (e.target.id === "setPwBtn") {
    const input = $("#pw-type");
    const t = draftTypes[curType];
    if (!input.value) { toast("Enter a password first", true); return; }
    if (!settings.types.some(x => x.key === t.key)) { toast("Save the type first", true); return; }
    const remember = $("#pw-remember").checked;
    await post("/api/credentials", [{ type: t.key, username: $("#t-username").value, password: input.value, remember }]);
    input.value = "";
    toast(remember ? "Password saved (encrypted)" : "Password set for this session");
  }
  if (e.target.id === "setNewPwBtn" || e.target.id === "forgetNewPwBtn" || e.target.id === "promoteNewPwBtn") {
    const t = draftTypes[curType];
    if (!settings.types.some(x => x.key === t.key)) { toast("Save the type first", true); return; }
    const input = $("#newpw-type");
    try {
      if (e.target.id === "setNewPwBtn") {
        if (!input.value) { toast("Enter the new password first", true); return; }
        const remember = $("#newpw-remember").checked;
        await api("POST", "/api/credentials/new-password", { type: t.key, password: input.value, remember });
        input.value = "";
        toast(remember ? "New password saved (encrypted)" : "New password set for this session");
      } else if (e.target.id === "forgetNewPwBtn") {
        await api("POST", "/api/credentials/new-password", { type: t.key, password: "" });
        toast("New password forgotten");
      } else {
        if (!confirm(`Make the new password the ${t.displayName || t.key} password? Do this once every switch of this type has the new password.`)) return;
        await api("POST", "/api/credentials/promote", { type: t.key });
        toast("The new password is now the password");
      }
    } catch (err) { toast(err.message, true); }
  }
  if (e.target.id === "forgetPwBtn") {
    const t = draftTypes[curType];
    const live = state?.types.find(x => x.key === t.key);
    if (!live?.passwordSet && !live?.passwordSaved) { toast("No password to forget"); return; }
    if (!confirm(`Forget the ${t.displayName || t.key} password${live.passwordSaved ? ", including the saved copy" : ""}?`)) return;
    await post("/api/credentials/forget", { type: t.key });
    toast("Password forgotten");
  }
});

// Quick toolbar settings on the Run tab save immediately.
$("#subnetsInput").addEventListener("change", e => saveSettings({ ...settings, maxConcurrentSubnets: Number(e.target.value) }, true));
$$("[data-quick]").forEach(el => el.addEventListener("change", () =>
  saveSettings({ ...settings, [el.dataset.quick]: el.type === "checkbox" ? el.checked : el.value }, true)));

function renderCredentialState() {
  const el = $("#cred-type");
  const t = draftTypes[curType];
  if (!el || !t || !state) return;
  const live = state.types.find(x => x.key === t.key);
  el.textContent = live?.passwordSaved ? "Password saved on this server (encrypted); used after restarts"
    : live?.passwordSet ? "Password set for this session only"
    : "No password yet; you'll be asked when you press Start";
  el.className = "cred-state " + (live?.passwordSet ? "ok" : "missing");
  const saved = String(!!live?.passwordSaved);
  if (el.dataset.saved !== saved) { el.dataset.saved = saved; $("#pw-remember").checked = saved === "true"; }
  const nel = $("#newcred-type");
  if (!nel) return;
  nel.textContent = live?.newPasswordSaved ? "New password saved on this server (encrypted)"
    : live?.newPasswordSet ? "New password set for this session only" : "No new password set";
  nel.className = "cred-state " + (live?.newPasswordSet ? "ok" : "");
  $("#forgetNewPwBtn").disabled = $("#promoteNewPwBtn").disabled = !live?.newPasswordSet;
  const nsaved = String(!!live?.newPasswordSaved);
  if (nel.dataset.saved !== nsaved) { nel.dataset.saved = nsaved; $("#newpw-remember").checked = nsaved === "true"; }
}

async function loadFirmwareList() {
  try {
    const files = await api("GET", "/api/tftp/files");
    $("#firmwareFiles").innerHTML = files.map(f => `<option value="${esc(f)}">`).join("");
  } catch { /* ignore */ }
}

$("#uiPwForm").addEventListener("submit", async e => {
  e.preventDefault();
  const cur = $("#uiPwCurrent"), np = $("#uiPwNew"), rep = $("#uiPwRepeat");
  if (np.value.length < 8) { toast("The new password must be at least 8 characters.", true); return; }
  if (np.value !== rep.value) { toast("The new passwords don't match.", true); return; }
  try {
    await api("POST", "/api/ui-password", { current: cur.value, newPassword: np.value });
    cur.value = np.value = rep.value = "";
    toast("UI password changed");
  } catch (err) { toast(err.message, true); }
});

$("#logoutBtn").addEventListener("click", async () => { await post("/api/logout"); location.href = "/login.html"; });

// ---------------------------------------------------------------- init
buildForms();
loadSettings().then(connect).catch(e => toast(e.message, true));
