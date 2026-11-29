"use strict";

// ---------------------------------------------------------------- helpers
const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

async function api(method, url, body) {
  const res = await fetch(url, {
    method,
    headers: { "X-Requested-With": "SwitchUpdater", ...(body !== undefined ? { "Content-Type": "application/json" } : {}) },
    body: body !== undefined ? JSON.stringify(body) : undefined,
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

function fmtBytes(n) {
  if (n == null) return "";
  if (n < 1024) return n + " B";
  if (n < 1024 * 1024) return (n / 1024).toFixed(1) + " KB";
  return (n / 1024 / 1024).toFixed(1) + " MB";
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
const ticked = new Set();     // switches ticked for "Run script on selected"
let lastTicked = null;        // anchor for shift-click ranges

// ---------------------------------------------------------------- tabs
function showTab(name) {
  $$(".tabs button").forEach(b => b.classList.toggle("active", b.dataset.tab === name));
  $$(".tab").forEach(s => s.classList.toggle("active", s.id === "tab-" + name));
  if (name === "forti" || name === "cbs") loadFirmwareList();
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

function render() {
  if (!state) return;
  const running = state.isRunning;

  // toolbar
  $("#startBtn").disabled = running;
  $("#stopBtn").disabled = !running || state.isStopping;
  $("#abortBtn").disabled = !running;
  $("#retryBtn").disabled = running;
  $("#resetBtn").disabled = running;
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
      <td>${esc(s.name)}</td>
      <td class="mono small">${esc(s.host)}</td>
      <td>${esc(s.typeText)}</td>
      <td class="mono small">${esc(s.subnet)}</td>
      <td class="stage-col">${stageCell(s)}</td>
      <td class="mono small">${esc(s.versionBefore)}</td>
      <td class="mono small">${esc(s.versionAfter)}</td>
      <td class="num">${esc(s.elapsed)}</td>
      <td class="msg" title="${esc(s.message)}">${esc(s.message)}</td>
    </tr>`).join("");
  const tbody = $("#switchTable tbody");
  if (tbody.dataset.html !== rows) { tbody.innerHTML = rows; tbody.dataset.html = rows; }
  $("#emptyList").hidden = state.switches.length > 0;
  if (selectedId == null && state.switches.length) select(state.switches[0].id);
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
  $("#scriptMixed").textContent = `The selection mixes ${types.join(" and ")} switches, which use different commands (e.g. FortiSwitch "execute reboot", CBS "reload").`;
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
  $("#dVersion").textContent = s.versionBefore || s.versionAfter ? `${s.versionBefore}  →  ${s.versionAfter}` : "";
  $("#dFirmware").textContent = s.firmware;
  $("#dBackup").textContent = s.backupFile;
}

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
$("#retryBtn").addEventListener("click", () => post("/api/retry"));
$("#resetBtn").addEventListener("click", () => post("/api/reset"));

async function startRun(credentials) {
  try {
    await api("POST", "/api/start", { credentials: credentials ?? [] });
    toast("Run started");
  } catch (e) {
    if (e.status === 409 && e.data?.missing) askPasswords(e.data.missing, startRun);
    else toast(e.message, true);
  }
}

let afterPasswords = startRun;
function askPasswords(missing, then) {
  afterPasswords = then;
  const fields = $("#pwFields");
  fields.innerHTML = missing.map(m => `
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
  $("#pwDialog").close();
  afterPasswords(list);
});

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
  { h: "Login and firmware" },
  { k: "username", label: "Username", t: "text" },
  { cred: true },
  { k: "port", label: "SSH port", t: "int" },
  { k: "firmwareFile", label: "Firmware file (default)", t: "text", list: "firmwareFiles", mono: true,
    hint: "File in the TFTP firmware folder. Can be overridden per switch in the list." },
  { k: "targetVersion", label: "Target version", t: "text", mono: true, ph: "optional, e.g. v7.4.3 or 3.3.0.16",
    hint: "Checked before the pre-update commands (skip) and after the reboot (verify)." },
  { k: "backupFileName", label: "Backup file name", t: "text", mono: true },
  { h: "Pre-update commands" },
  { k: "preUpdateCommands", label: "Run after the backup, before the firmware download. One per line; # lines are ignored.", t: "area", wide: true },
  { h: "Post-update commands" },
  { k: "postUpdateCommands", label: "Run after the switch is back on the new firmware (or after the pre-update commands when not upgrading).", t: "area", wide: true },
  { adv: true },
  { k: "sessionInitCommands", label: "Session init commands", t: "area" },
  { k: "identifyCommand", label: "Identify command", t: "text", mono: true },
  { k: "identifyPattern", label: "Identify regex", t: "text", mono: true },
  { k: "hostnamePattern", label: "Hostname regex", t: "text", mono: true },
  { k: "versionCommand", label: "Version command", t: "text", mono: true },
  { k: "versionPattern", label: "Version regex", t: "text", mono: true },
  { k: "backupCommands", label: "Backup commands", t: "area" },
  { k: "upgradeCommands", label: "Upgrade commands", t: "area", hint: "The last command must make the switch reboot." },
  { k: "errorPattern", label: "Error regex", t: "text", mono: true },
  { k: "confirmResponse", label: "Answer to (y/n) questions", t: "text", mono: true },
];

function fieldHtml(f, prefix) {
  if (f.h) return `<h3>${esc(f.h)}</h3>`;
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

function buildForms() {
  $("#generalForm").innerHTML = GENERAL.map(f => fieldHtml(f, "g-")).join("");
  for (const key of ["fortiSwitch", "ciscoCbs"]) {
    const type = key === "fortiSwitch" ? "FortiSwitch" : "CiscoCbs";
    let html = `<div class="form">`, inAdv = false;
    for (const f of PROFILE) {
      if (f.cred) {
        html += `<div class="row"><label>Password</label><div style="display:flex;gap:8px;align-items:center">
          <input type="password" id="pw-${key}" autocomplete="off" placeholder="kept in memory only" style="flex:1">
          <button type="button" data-setpw="${type}" data-key="${key}">Set</button></div>
          <div class="hint"><span class="cred-state" id="cred-${key}"></span></div></div>`;
        continue;
      }
      if (f.adv) {
        html += `<details class="advanced"><summary>Advanced</summary><p class="help">Placeholders: {tftp} {firmware} {backupfile} {name} {hostname} {host} {date} {time} {type}. (y/n) questions are answered automatically and paging prompts are skipped.</p>`;
        inAdv = true;
        continue;
      }
      html += fieldHtml(f, key + "-");
    }
    if (inAdv) html += `</details>`;
    html += `<div class="toolbar" style="margin-top:18px"><button type="button" class="primary save-settings">Save settings</button>
             <button type="button" data-defaults="${type}">Restore default commands and patterns</button></div></div>`;
    $("#profile-" + key).innerHTML = html;
  }
}

function fillForms() {
  const fill = (root, obj) => $$("[data-k]", root).forEach(el => {
    const v = obj[el.dataset.k];
    if (el.type === "checkbox") el.checked = !!v;
    else el.value = v ?? "";
  });
  fill($("#generalForm"), settings);
  fill($("#profile-fortiSwitch"), settings.fortiSwitch);
  fill($("#profile-ciscoCbs"), settings.ciscoCbs);
  $("#subnetsInput").value = settings.maxConcurrentSubnets;
  $$("[data-quick]").forEach(cb => (cb.checked = !!settings[cb.dataset.quick]));
  if (document.activeElement !== $("#listText")) $("#listText").value = settings.switchListText;
}

function readForms() {
  const read = (root, obj) => $$("[data-k]", root).forEach(el => {
    const k = el.dataset.k;
    obj[k] = el.type === "checkbox" ? el.checked : el.type === "number" ? Number(el.value) : el.value;
  });
  const s = structuredClone(settings);
  read($("#generalForm"), s);
  read($("#profile-fortiSwitch"), s.fortiSwitch);
  read($("#profile-ciscoCbs"), s.ciscoCbs);
  return s;
}

async function loadSettings() {
  settings = await api("GET", "/api/settings");
  fillForms();
}

async function saveSettings(s, quiet = false) {
  try {
    settings = await api("PUT", "/api/settings", s);
    fillForms();
    if (!quiet) toast("Settings saved");
  } catch (e) {
    toast(e.message, true);
    fillForms();
  }
}

document.addEventListener("click", async e => {
  if (e.target.closest(".save-settings")) saveSettings(readForms());
  const d = e.target.closest("[data-defaults]");
  if (d) {
    try { settings = await api("POST", `/api/profiles/${d.dataset.defaults}/defaults`); fillForms(); toast("Defaults restored"); }
    catch (err) { toast(err.message, true); }
  }
  const p = e.target.closest("[data-setpw]");
  if (p) {
    const input = $("#pw-" + p.dataset.key);
    if (!input.value) { toast("Enter a password first", true); return; }
    const username = $(`#${p.dataset.key}-username`).value;
    await post("/api/credentials", [{ type: p.dataset.setpw, username, password: input.value }]);
    input.value = "";
    toast("Password set for this session");
  }
});

// Quick toolbar settings on the Run tab save immediately.
$("#subnetsInput").addEventListener("change", e => saveSettings({ ...settings, maxConcurrentSubnets: Number(e.target.value) }, true));
$$("[data-quick]").forEach(cb => cb.addEventListener("change", () => saveSettings({ ...settings, [cb.dataset.quick]: cb.checked }, true)));

function renderCredentialState() {
  for (const key of ["fortiSwitch", "ciscoCbs"]) {
    const el = $("#cred-" + key);
    if (!el) continue;
    const set = state.passwordsSet[key];
    el.textContent = set ? "Password set for this session" : "No password yet; you'll be asked when you press Start";
    el.className = "cred-state " + (set ? "ok" : "missing");
  }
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
