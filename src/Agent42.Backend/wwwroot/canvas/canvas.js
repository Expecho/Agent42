// Agent 42 · Canvas owner page (ADR 0166). A board that outside agents write widgets onto over MCP while the owner
// watches: a pan/zoom world, drag + resize persisted through /api/canvases, and a live stream (snapshot first, then
// deltas; any delta at or below the snapshot revision is dropped). Agent-authored content is UNTRUSTED: it is set as
// textContent everywhere, except markdown, which goes only through DOMPurify.sanitize(marked.parse(...)). One classic
// script, like /fleet/ (see index.html).
"use strict";

(function () {
  const $ = s => document.querySelector(s);

  // Grid geometry. Widget x/y/w/h are GRID units on an unbounded board: x and y within +/-MAX_COORD, width 1-MAX_W,
  // height 1-MAX_H (mirrors CanvasLimits.MaxCoordinate / MaxWidgetWidth / MaxWidgetHeight, which the server enforces).
  // COLUMNS is only the flow strip: where auto-placement fills and where the group-by-tag view wraps. One column is COL px
  // wide and one row ROW px tall at zoom 1. INSET keeps a visible gutter between neighbouring widgets.
  const COLUMNS = 12, MAX_W = 60, MAX_H = 60, MAX_COORD = 10000;
  const COL = 72, ROW = 36, INSET = 4;
  const MIN_ZOOM = 0.1, MAX_ZOOM = 4;
  const LAST_KEY = "agent42.canvas.last";
  const VIEW_KEY = "agent42.canvas.view.";   // + canvas id: { mode: "board" | "tag", collapsed: [group keys] }
  const HEAD_ROWS = 2;                       // height of a group header band, in grid rows

  const S = {
    canvases: [],            // [{ id, title, created }]
    current: null,           // the open canvas id
    rev: 0, snapRev: 0,
    widgets: new Map(),      // widget id -> { w, el, parts, token, contentRev, pending, dragging }
    es: null, retry: 0, retryTimer: null,
    view: { x: 8, y: 8, k: 1 },
    agents: [],              // GET /api/canvas-agents
    revealed: null,          // { name, key }: a raw key, held ONLY until the owner dismisses it
    editing: null,           // null | "new" | agent id
    share: null,             // { enabled, url, includeHtmlAndImages } of the open canvas, while the share panel is open
    focusId: null,           // a widget id from ?w=, focused once after the first snapshot of the linked canvas
    history: null,           // { id, rows } of the widget whose history panel is open
    filter: new Set(),       // tags the board is filtered by (match any); never persisted
    group: { on: false, collapsed: new Set() },   // the By tag view: read-only, persisted per canvas (VIEW_KEY)
    layout: null,            // groupLayout() of the shown widgets while grouped, else null
    heads: [],               // the group header elements in #world
    batching: false,         // true while a snapshot is applied: the view is refreshed once at the end
    tick: null,              // the 60 s interval that rewrites the relative times
  };

  // ---------- helpers ----------

  // Element builder. Text is always textContent; there is no HTML path.
  function h(tag, props, ...kids) {
    const el = document.createElement(tag);
    for (const [k, v] of Object.entries(props || {})) {
      if (v === undefined || v === null || v === false) continue;
      if (k === "class") el.className = v;
      else if (k === "text") el.textContent = v;
      else if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
      else if (v === true) el.setAttribute(k, "");
      else el.setAttribute(k, v);
    }
    for (const kid of kids) if (kid) el.append(kid);
    return el;
  }

  async function api(method, path, body) {
    try {
      const res = await fetch(path, {
        method,
        headers: body === undefined ? {} : { "content-type": "application/json" },
        body: body === undefined ? undefined : JSON.stringify(body),
        credentials: "same-origin",
      });
      $("#signInBanner").hidden = res.status !== 401;
      const text = await res.text();
      let data = null;
      try { data = text ? JSON.parse(text) : null; } catch { data = null; }
      return { ok: res.ok, status: res.status, data };
    } catch {
      return { ok: false, status: 0, data: { error: "The server is not reachable." } };
    }
  }

  const errorOf = r => (r.data && r.data.error) || `Request failed (${r.status || "offline"}).`;

  let toastTimer = null;
  function toast(message) {
    const el = $("#toast");
    el.textContent = message;
    el.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { el.hidden = true; }, 5000);
  }

  function remember(id) { try { localStorage.setItem(LAST_KEY, id); } catch { /* not remembered */ } }
  function recall() { try { return localStorage.getItem(LAST_KEY); } catch { return null; } }

  // A prompt/confirm dialog. Resolves to the input's text (when `input` is set), true (a confirmation) or null.
  function ask({ title, text, input, value, confirm, danger }) {
    const dlg = $("#dlg"), field = $("#dlgInput"), ok = $("#dlgOk");
    $("#dlgTitle").textContent = title;
    $("#dlgText").textContent = text || "";
    $("#dlgText").hidden = !text;
    field.hidden = !input;
    field.value = value || "";
    ok.textContent = confirm || "OK";
    ok.className = "btn " + (danger ? "danger" : "primary");
    return new Promise(resolve => {
      let answer = null;
      const done = () => { dlg.removeEventListener("close", done); resolve(answer); };
      $("#dlgForm").onsubmit = () => { answer = input ? field.value.trim() : true; };
      $("#dlgCancel").onclick = () => dlg.close();
      dlg.addEventListener("close", done);
      dlg.showModal();
      if (input) { field.focus(); field.select(); } else ok.focus();
    });
  }

  function setConn(state) {
    const el = $("#conn");
    el.className = "conn" + (state === "on" ? " on" : state === "off" ? " off" : "");
    el.title = state === "on" ? "Live" : state === "off" ? "Disconnected, retrying" : "Connecting";
  }

  // ---------- viewport: pan and zoom ----------

  function applyView() {
    const { x, y, k } = S.view;
    $("#world").style.transform = `translate(${x}px, ${y}px) scale(${k})`;
    $("#zoomLevel").textContent = Math.round(k * 100) + "%";
    paintGrid();
  }

  // The dot grid is painted on the full-size #bg and follows the view, so it covers the whole viewport at any pan or
  // zoom (the board has no visible edge). Cells are doubled while they would be denser than ~14 px, so a far zoom-out
  // stays a faint texture instead of a grey wash.
  function paintGrid() {
    const { x, y, k } = S.view;
    let n = 1;
    while (COL * k * n < 14 && n < 64) n *= 2;
    const bg = $("#bg").style;
    bg.backgroundSize = `${COL * k * n}px ${ROW * k * n}px`;
    bg.backgroundPosition = `${x - 1}px ${y - 1}px`;
  }

  function zoomAt(factor, cx, cy) {
    const v = S.view;
    const k = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, v.k * factor));
    // Keep the world point under (cx, cy) fixed while the scale changes.
    v.x = cx - (cx - v.x) * (k / v.k);
    v.y = cy - (cy - v.y) * (k / v.k);
    v.k = k;
    applyView();
  }

  function fitWidth() {
    const vp = $("#viewport").getBoundingClientRect();
    const k = Math.min(1, Math.max(MIN_ZOOM, (vp.width - 16) / (COLUMNS * COL)));
    S.view = { k, x: Math.max(8, (vp.width - COLUMNS * COL * k) / 2), y: 8 };
    applyView();
  }

  // Zoom and pan so every shown widget is in view (a board with none falls back to fit-to-width).
  function fitAll() {
    let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
    for (const rec of S.widgets.values()) {
      if (!isShown(rec)) continue;
      const g = effective(rec);
      x0 = Math.min(x0, g.x); y0 = Math.min(y0, g.y);
      x1 = Math.max(x1, g.x + g.w); y1 = Math.max(y1, g.y + g.h);
    }
    if (!Number.isFinite(x0)) return fitWidth();
    const vp = $("#viewport").getBoundingClientRect(), pad = 24;
    const bw = (x1 - x0) * COL, bh = (y1 - y0) * ROW;
    const k = Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, Math.min((vp.width - pad * 2) / bw, (vp.height - pad * 2) / bh)));
    S.view = { k, x: (vp.width - bw * k) / 2 - x0 * COL * k, y: (vp.height - bh * k) / 2 - y0 * ROW * k };
    applyView();
  }

  function initViewport() {
    const vp = $("#viewport"), bg = $("#bg");
    $("#zoomIn").onclick = () => { const r = vp.getBoundingClientRect(); zoomAt(1.2, r.width / 2, r.height / 2); };
    $("#zoomOut").onclick = () => { const r = vp.getBoundingClientRect(); zoomAt(1 / 1.2, r.width / 2, r.height / 2); };
    $("#zoomLevel").onclick = fitWidth;
    $("#zoomFit").onclick = fitAll;

    vp.addEventListener("wheel", ev => {
      const body = ev.target.closest && ev.target.closest(".w-body");
      const scrolls = body && body.scrollHeight > body.clientHeight + 1 && !ev.ctrlKey;
      if (scrolls) return;                       // let a long widget scroll itself
      ev.preventDefault();
      const r = vp.getBoundingClientRect();
      if (ev.ctrlKey) zoomAt(Math.exp(-ev.deltaY * 0.01), ev.clientX - r.left, ev.clientY - r.top);
      else { S.view.x -= ev.deltaX; S.view.y -= ev.deltaY; applyView(); }
    }, { passive: false });

    // Drag the empty background to pan. Touch included: #bg alone has touch-action: none, so a widget body keeps
    // its own scrolling.
    bg.addEventListener("pointerdown", ev => {
      if (ev.button !== 0) return;
      bg.setPointerCapture(ev.pointerId);
      bg.classList.add("panning");
      const start = { px: ev.clientX, py: ev.clientY, x: S.view.x, y: S.view.y };
      const move = e => { S.view.x = start.x + e.clientX - start.px; S.view.y = start.y + e.clientY - start.py; applyView(); };
      const up = () => {
        bg.classList.remove("panning");
        bg.removeEventListener("pointermove", move);
        bg.removeEventListener("pointerup", up);
        bg.removeEventListener("pointercancel", up);
      };
      bg.addEventListener("pointermove", move);
      bg.addEventListener("pointerup", up);
      bg.addEventListener("pointercancel", up);
    });
  }

  // The world box only sizes the group view (the viewport clips and the transform pans, so no scroll extent comes from it);
  // a widget at a negative position still renders, because #world does not clip its children.
  function growWorld() {
    let bottom = 20;
    for (const rec of S.widgets.values()) {
      if (!isShown(rec)) continue;
      const g = effective(rec);
      bottom = Math.max(bottom, g.y + g.h + 8);
    }
    if (S.group.on && S.layout) bottom = Math.max(bottom, S.layout.bottom + 8);   // the header bands count too
    const world = $("#world");
    world.style.width = COLUMNS * COL + "px";
    world.style.height = bottom * ROW + "px";
  }

  // ---------- canvases: list, create, rename, delete ----------

  // The sidebar list (titles set as text only). The search box filters by title; the open canvas is the selected row.
  function renderCanvasList() {
    const q = $("#canvasSearch").value.trim().toLowerCase();
    const rows = S.canvases.filter(c => !q || (c.title || "").toLowerCase().includes(q));
    const list = $("#canvasList");
    if (!rows.length) {
      const text = S.canvases.length ? "No canvas matches." : "No canvases yet.";
      list.replaceChildren(h("div", { class: "sb-empty muted", text }));
      return;
    }
    list.replaceChildren(...rows.map(c => h("button", {
      type: "button", class: "task-item canvas-item" + (c.id === S.current ? " sel" : ""), role: "listitem",
      "aria-current": c.id === S.current ? "true" : undefined,
      onclick: () => { closeNav(); if (c.id !== S.current) openCanvas(c.id); },
    }, h("span", { class: "task-title", text: c.title }))));
  }

  function renderPicker() {
    renderCanvasList();
    const none = !S.current;
    const title = S.canvases.find(c => c.id === S.current)?.title;
    $("#canvasTitle").textContent = title || (S.canvases.length ? "Pick a canvas" : "No canvas");
    $("#canvasTitle").disabled = none;
    $("#renameBtn").disabled = none;
    $("#shareBtn").disabled = none;
    $("#viewBoard").disabled = none;
    $("#viewTag").disabled = none;
    renderRetention();
    $("#deleteBtn").disabled = none;
    $("#empty").hidden = !none;
    $("#emptyText").textContent = S.canvases.length === 0
      ? "No canvases yet. Create one, then point an agent at it from the Canvas agents panel."
      : "Pick a canvas in the list.";
    document.title = (title || "Canvas") + " — Agent 42";
  }

  // ---------- chrome: mobile sidebar flyout and the ... menu ----------

  function closeNav() {
    document.body.classList.remove("nav-open");
    $("#navBackdrop").hidden = true;
    $("#menuBtn").setAttribute("aria-expanded", "false");
  }

  function toggleNav() {
    const open = !document.body.classList.contains("nav-open");
    document.body.classList.toggle("nav-open", open);
    $("#navBackdrop").hidden = !open;
    $("#menuBtn").setAttribute("aria-expanded", String(open));
  }

  function closeMenu() { $("#moreMenu").open = false; }

  function initChrome() {
    $("#menuBtn").onclick = toggleNav;
    $("#navBackdrop").onclick = closeNav;
    $("#canvasSearch").oninput = renderCanvasList;
    $("#canvasTitle").onclick = renameCanvas;
    // A <details> neither closes on an outside click nor on Escape by itself.
    document.addEventListener("click", e => {
      const menu = $("#moreMenu");
      if (menu.open && !menu.contains(e.target)) closeMenu();
    });
    // Picking an action closes the menu; the retention select stays open for the change event.
    $("#moreMenu").addEventListener("click", e => { if (e.target.closest(".menu-item")) closeMenu(); });
  }

  async function loadCanvases() {
    const r = await api("GET", "/api/canvases");
    if (!r.ok) { toast(errorOf(r)); return false; }
    S.canvases = r.data || [];
    return true;
  }

  // The usage meter (ADR 0166 amendment, quotas): bytes of widget content and canvases against their caps. textContent only.
  async function loadUsage() {
    const r = await api("GET", "/api/canvas-usage");
    const el = $("#usage");
    if (!r.ok || !r.data) { el.hidden = true; return; }
    const mb = n => (n / (1024 * 1024)).toFixed(1);
    el.textContent = `${mb(r.data.totalBytes)} / ${mb(r.data.maxBytes)} MB · ${r.data.canvases} / ${r.data.maxCanvases} canvases`;
    el.classList.toggle("warn", r.data.totalBytes >= r.data.maxBytes * 0.9 || r.data.canvases >= r.data.maxCanvases);
    el.hidden = false;
  }

  // Idle retention (ADR 0166 amendment): off by default; a preset deletes the canvas, widgets and all, after that many days without a
  // change. A shared canvas is never swept. The note is the warning, shown whenever a preset is set. textContent only.
  const RETENTION_PRESETS = [
    [0, "Never (keep forever)"], [30, "After 30 idle days"], [90, "After 90 idle days"], [365, "After 365 idle days"],
  ];

  function renderRetention() {
    const sel = $("#retentionSelect");
    if (!sel.options.length) {
      sel.replaceChildren(...RETENTION_PRESETS.map(([days, label]) => h("option", { value: String(days), text: label })));
    }
    const c = S.canvases.find(x => x.id === S.current);
    const days = c?.retentionDays || 0;
    sel.disabled = !c;
    sel.value = String(days);
    const note = $("#retentionNote");
    note.hidden = days === 0;
    note.textContent = days === 0 ? "" :
      `Warning: this canvas and all of its widgets are deleted after ${days} days without a change. A shared canvas is kept.`;
  }

  async function setRetention() {
    const c = S.canvases.find(x => x.id === S.current);
    if (!c) return;
    const days = Number($("#retentionSelect").value);
    const r = await api("PUT", `/api/canvases/${encodeURIComponent(c.id)}/retention`, { days });
    if (!r.ok) toast(errorOf(r)); else c.retentionDays = r.data.retentionDays;
    renderRetention();
  }

  async function createCanvas() {
    const title = await ask({ title: "New canvas", text: "Give the canvas a name.", input: true, value: "My canvas", confirm: "Create" });
    if (title === null) return;
    const r = await api("POST", "/api/canvases", { title });
    if (!r.ok) { toast(errorOf(r)); return; }
    S.canvases.unshift(r.data);
    openCanvas(r.data.id);
    void loadUsage();
  }

  async function renameCanvas() {
    const c = S.canvases.find(x => x.id === S.current);
    if (!c) return;
    const title = await ask({ title: "Rename canvas", input: true, value: c.title, confirm: "Rename" });
    if (title === null || title === c.title) return;
    const r = await api("PATCH", `/api/canvases/${encodeURIComponent(c.id)}`, { title });
    if (!r.ok) { toast(errorOf(r)); return; }
    c.title = title;
    renderPicker();
  }

  async function deleteCanvas() {
    const c = S.canvases.find(x => x.id === S.current);
    if (!c) return;
    const yes = await ask({
      title: "Delete this canvas?",
      text: `"${c.title}" and all of its widgets will be removed. This cannot be undone.`,
      confirm: "Delete", danger: true,
    });
    if (!yes) return;
    const r = await api("DELETE", `/api/canvases/${encodeURIComponent(c.id)}`);
    if (!r.ok) { toast(errorOf(r)); return; }
    dropCanvas(c.id);
  }

  // The canvas is gone (deleted here, or by another tab): forget it and open the next one.
  function dropCanvas(id) {
    S.canvases = S.canvases.filter(c => c.id !== id);
    void loadUsage();
    if (S.current === id) {
      S.focusId = null;
      closeShare();
      closeStream();
      clearWidgets();
      S.current = null;
      const next = S.canvases[0];
      if (next) openCanvas(next.id); else { setUrl(null); renderPicker(); }
    } else {
      renderPicker();
    }
  }

  function setUrl(id) {
    const url = id ? `?canvas=${encodeURIComponent(id)}` : location.pathname;
    try { history.replaceState(null, "", url); } catch { /* not critical */ }
  }

  function openCanvas(id) {
    closeShare();
    closeStream();
    clearWidgets();
    S.current = id;
    S.rev = S.snapRev = 0;
    S.filter = new Set();
    S.group = loadView(id);
    S.layout = null;
    remember(id);
    setUrl(id);
    renderPicker();
    fitWidth();
    connect();
  }

  // ---------- live stream ----------

  function closeStream() {
    clearTimeout(S.retryTimer);
    if (S.es) { S.es.close(); S.es = null; }
  }

  function parse(data) { try { return JSON.parse(data); } catch { return null; } }

  function connect() {
    const id = S.current;
    if (!id) return;
    setConn("connecting");
    const es = new EventSource(`/api/canvases/${encodeURIComponent(id)}/events`);
    S.es = es;

    es.addEventListener("snapshot", e => {
      const snap = parse(e.data);
      if (!snap || S.current !== id) return;
      S.retry = 0;
      S.snapRev = S.rev = snap.rev;
      setConn("on");
      applySnapshot(snap);
    });
    es.addEventListener("resnapshot", () => reconnect(id, 0));

    // A delta at or below the snapshot revision is already inside the snapshot: drop it.
    const delta = (type, fn) => es.addEventListener(type, e => {
      const d = parse(e.data);
      if (!d || S.current !== id || d.rev <= S.snapRev) return;
      S.rev = Math.max(S.rev, d.rev);
      fn(d);
    });
    delta("widget-added", d => upsert(d.widget, true));
    delta("widget-updated", d => upsert(d.widget, true));
    delta("widget-moved", d => upsert(d.widget, false));
    delta("widget-answered", d => upsert(d.widget, true));
    delta("widget-removed", d => removeWidget(d.widgetId));
    delta("canvas-renamed", d => {
      const c = S.canvases.find(x => x.id === id);
      if (c) { c.title = d.title; renderPicker(); }
    });
    delta("canvas-deleted", () => { toast("This canvas was deleted."); dropCanvas(id); });

    es.onerror = () => { if (S.es === es) reconnect(id, undefined); };
  }

  // Backoff reconnect: 1 s, 2 s, 4 s ... capped at 30 s. `delay` 0 reconnects at once (resnapshot).
  function reconnect(id, delay) {
    if (S.current !== id) return;
    closeStream();
    setConn("off");
    const wait = delay ?? Math.min(30000, 1000 * 2 ** S.retry++);
    S.retryTimer = setTimeout(async () => {
      if (S.current !== id) return;
      // EventSource hides the status of a refused stream, so a plain GET tells "gone" from "network".
      const probe = await api("GET", `/api/canvases/${encodeURIComponent(id)}`);
      if (probe.status === 404) { toast("This canvas no longer exists."); dropCanvas(id); return; }
      connect();
    }, wait);
  }

  // ---------- widgets ----------

  function clearWidgets() {
    for (const rec of S.widgets.values()) destroyCharts(rec.parts.body);
    S.widgets.clear();
    S.heads = [];
    S.layout = null;
    clearInterval(S.tick);
    S.tick = null;
    $("#tagBar").replaceChildren();
    $("#tagBar").hidden = true;
    $("#world").replaceChildren();
  }

  function applySnapshot(snap) {
    const seen = new Set(snap.widgets.map(w => w.id));
    S.batching = true;
    try {
      for (const id of [...S.widgets.keys()]) if (!seen.has(id)) removeWidget(id);
      for (const w of snap.widgets) {
        const rec = S.widgets.get(w.id);
        upsert(w, !rec || rec.contentRev !== w.rev);
      }
    } finally {
      S.batching = false;
    }
    refreshView();
    refreshBadges();
    focusLinked();
    startTick();
  }

  // A chat link (/canvas/?c={canvas}&w={widget}): pan the widget into view and highlight it once. A widget that is gone
  // (deleted since the link was written) is a notice, not an error: the canvas stays open. The widget can sit anywhere on
  // the unbounded board, so the view pans on both axes to centre it (or pin its top-left corner when it is larger than the view).
  function focusLinked() {
    const id = S.focusId;
    if (!id) return;
    S.focusId = null;
    const rec = S.widgets.get(id);
    if (!rec) { toast("That widget no longer exists."); return; }
    // A filter that hides the widget is cleared, and a collapsed group that holds it is expanded, so the link always lands.
    let changed = false;
    if (S.filter.size && !matchesFilter(rec)) { S.filter.clear(); changed = true; }
    if (S.group.on && S.group.collapsed.delete(groupKey(rec.w))) { saveView(); changed = true; }
    if (changed) refreshView();
    const vp = $("#viewport").getBoundingClientRect();
    const k = S.view.k;
    const g = effective(rec);
    const left = g.x * COL, width = g.w * COL, top = g.y * ROW, height = g.h * ROW;
    S.view.x = width * k > vp.width ? 12 - left * k : vp.width / 2 - (left + width / 2) * k;
    S.view.y = height * k > vp.height ? 12 - top * k : vp.height / 2 - (top + height / 2) * k;
    applyView();
    rec.el.classList.add("focus");
    setTimeout(() => rec.el.classList.remove("focus"), 3500);
  }

  function removeWidget(id) {
    const rec = S.widgets.get(id);
    if (!rec) return;
    destroyCharts(rec.parts.body);
    rec.el.remove();
    S.widgets.delete(id);
    if (S.history && S.history.id === id) closeHistory();
    refreshView();
    refreshBadges();
  }

  function upsert(w, refetch) {
    let rec = S.widgets.get(w.id);
    const isNew = !rec;
    if (isNew) {
      rec = { w, token: 0, contentRev: -1, pending: 0, dragging: false };
      buildWidget(rec);
      S.widgets.set(w.id, rec);
      $("#world").append(rec.el);
    } else {
      // While the owner is dragging, or a placement write is in flight, the local geometry is the truth.
      const busy = rec.dragging || rec.pending > 0;
      rec.w = busy ? { ...w, x: rec.w.x, y: rec.w.y, w: rec.w.w, h: rec.w.h } : w;
    }
    rec.parts.title.textContent = w.title || w.kind;
    renderExpiry(rec);
    renderTimes(rec);
    if (isNew || refetch) refreshContent(rec);
    refreshView();
    refreshBadges();
    if (refetch && S.history && S.history.id === w.id) void loadHistory();
  }

  function place(rec) {
    const { x, y, w, h, z } = effective(rec);
    rec.el.hidden = !isShown(rec);
    const s = rec.el.style;
    s.left = x * COL + INSET + "px";
    s.top = y * ROW + INSET + "px";
    s.width = w * COL - INSET * 2 + "px";
    s.height = h * ROW - INSET * 2 + "px";
    s.zIndex = rec.dragging ? 100000 : 1 + (z || 0);
  }

  function buildWidget(rec) {
    const title = h("span", { class: "w-title" });
    const badge = h("span", { class: "w-badge" });
    const expiry = h("span", { class: "w-expiry", hidden: true });
    const expire = h("select", { class: "w-exp", "aria-label": "Remove this widget automatically after", title: "Remove after" });
    const tags = h("span", { class: "w-tags" });
    const times = h("span", { class: "w-times" });
    const tagBtn = h("button", { class: "w-tag-btn", type: "button", "aria-label": "Edit tags", title: "Edit tags", text: "#" });
    const hist = h("button", { class: "w-hist", type: "button", "aria-label": "Widget history", title: "History", text: "⟲" });
    const del = h("button", { class: "w-del", type: "button", "aria-label": "Delete widget", title: "Delete widget", text: "×" });
    const head = h("div", { class: "w-head" }, title, badge, hist, del);
    const foot = h("div", { class: "w-foot" }, tags, times, expiry, expire, tagBtn);
    const body = h("div", { class: "w-body" });
    const grip = h("div", { class: "w-grip", title: "Resize" });
    rec.el = h("section", { class: "widget", "data-widget": rec.w.id, "data-kind": rec.w.kind }, head, body, foot, grip);
    rec.parts = { title, badge, body, head, foot, expiry, expire, tags, times };
    tagBtn.addEventListener("pointerdown", ev => ev.stopPropagation());
    tagBtn.addEventListener("click", () => editTags(rec));

    // Widget expiry (ADR 0166 amendment): opt-in, default "never". A question has its own deadline, so it gets no menu.
    expire.addEventListener("pointerdown", ev => ev.stopPropagation());
    expire.addEventListener("change", () => setExpiry(rec, Number(expire.value)));

    hist.addEventListener("pointerdown", ev => ev.stopPropagation());
    hist.addEventListener("click", () => openHistory(rec));
    del.addEventListener("pointerdown", ev => ev.stopPropagation());
    del.addEventListener("click", () => deleteWidget(rec));
    head.addEventListener("pointerdown", ev => startGesture(ev, rec, head, "move"));
    grip.addEventListener("pointerdown", ev => startGesture(ev, rec, grip, "resize"));
  }

  // ---------- tags, times, filter and the By tag view (ADR 0166 amendment) ----------

  // A tag is untrusted agent text: it only ever reaches the page through textContent, and is matched by exact string.
  const tagsOf = w => (Array.isArray(w.tags) ? w.tags : []);
  const UNTAGGED = "";                                   // group key of a widget without tags (a real tag is never empty)
  const groupKey = w => tagsOf(w)[0] || UNTAGGED;        // a widget is filed under its FIRST tag only
  const matchesFilter = rec => !S.filter.size || tagsOf(rec.w).some(t => S.filter.has(t));

  // Pure. The virtual geometry of the By tag view: groups by tag name (untagged last), widgets inside a group in stored reading order
  // (y, then x) flowed left to right over the 12 columns at their stored size, each group preceded by a header band.
  function groupLayout(widgets, collapsed) {
    const groups = new Map();
    for (const w of widgets) {
      const key = groupKey(w);
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push(w);
    }
    const keys = [...groups.keys()].sort((a, b) => (a === UNTAGGED) - (b === UNTAGGED) || (a < b ? -1 : a > b ? 1 : 0));
    const rects = new Map(), headers = [];
    let y = 0;
    for (const key of keys) {
      const list = groups.get(key).sort((a, b) => a.y - b.y || a.x - b.x);
      const isCollapsed = collapsed.has(key);
      headers.push({ key, name: key === UNTAGGED ? "untagged" : key, count: list.length, y, collapsed: isCollapsed });
      y += HEAD_ROWS;
      if (!isCollapsed) y = flowGroup(list, y, rects);
      y += 1;
    }
    return { rects, headers, bottom: y };
  }

  function flowGroup(list, top, rects) {
    let x = 0, rowTop = top, rowH = 0;
    for (const w of list) {
      // Display only (never written back): a widget wider than the strip is shown at the strip's width in this view.
      const ww = Math.min(w.w, COLUMNS);
      if (x + ww > COLUMNS) { x = 0; rowTop += rowH; rowH = 0; }
      rects.set(w.id, { x, y: rowTop, w: ww, h: w.h });
      x += ww;
      rowH = Math.max(rowH, w.h);
    }
    return rowTop + rowH;
  }

  // The ONE reader of a widget's geometry for display: the stored board position, or the virtual one while grouped.
  function effective(rec) {
    const r = S.group.on && S.layout ? S.layout.rects.get(rec.w.id) : null;
    return r ? { ...r, z: rec.w.z } : rec.w;
  }

  // Shown = passes the filter and, while grouped, is in an expanded group (the layout only holds the filtered widgets).
  function isShown(rec) {
    return S.group.on ? !!(S.layout && S.layout.rects.has(rec.w.id)) : matchesFilter(rec);
  }

  // Recompute everything derived from the widget set, the filter and the view: layout, headers, geometry, chips, world size.
  function refreshView() {
    if (S.batching) return;
    const present = new Set();
    for (const rec of S.widgets.values()) for (const t of tagsOf(rec.w)) present.add(t);
    for (const t of [...S.filter]) if (!present.has(t)) S.filter.delete(t);
    S.layout = S.group.on
      ? groupLayout([...S.widgets.values()].filter(matchesFilter).map(r => r.w), S.group.collapsed)
      : null;
    document.body.classList.toggle("grouped", S.group.on);
    renderGroupHeads();
    for (const rec of S.widgets.values()) { renderTags(rec); place(rec); }
    renderTagBar();
    renderViewToggle();
    growWorld();
  }

  function renderGroupHeads() {
    for (const el of S.heads) el.remove();
    S.heads = [];
    if (!S.layout) return;
    for (const hd of S.layout.headers) {
      const toggle = h("button", {
        type: "button", class: "grp-toggle", "aria-expanded": String(!hd.collapsed),
        "aria-label": `${hd.collapsed ? "Expand" : "Collapse"} group ${hd.name}`, text: hd.collapsed ? "▸" : "▾",
        onclick: () => toggleGroup(hd.key),
      });
      const el = h("div", { class: "grp-head" + (hd.collapsed ? " collapsed" : ""), "data-group": hd.name }, toggle,
        h("span", { class: "grp-name", text: hd.name }), h("span", { class: "grp-count", text: String(hd.count) }));
      el.style.left = INSET + "px";
      el.style.top = hd.y * ROW + INSET + "px";
      el.style.width = COLUMNS * COL - INSET * 2 + "px";
      el.style.height = HEAD_ROWS * ROW - INSET * 2 + "px";
      $("#world").append(el);
      S.heads.push(el);
    }
  }

  function renderTags(rec) {
    rec.parts.tags.replaceChildren(...tagsOf(rec.w).map(t => h("button", {
      type: "button", class: "tag-chip" + (S.filter.has(t) ? " on" : ""), text: t, title: `Filter by ${t}`,
      onpointerdown: ev => ev.stopPropagation(), onclick: () => toggleFilter(t),
    })));
  }

  function renderTagBar() {
    const counts = new Map();
    for (const rec of S.widgets.values()) for (const t of tagsOf(rec.w)) counts.set(t, (counts.get(t) || 0) + 1);
    const bar = $("#tagBar");
    bar.hidden = counts.size === 0;
    if (!counts.size) { bar.replaceChildren(); return; }
    const chips = [...counts].sort((a, b) => (a[0] < b[0] ? -1 : 1)).map(([t, n]) => h("button", {
      type: "button", class: "tag-chip" + (S.filter.has(t) ? " on" : ""), "aria-pressed": String(S.filter.has(t)),
      "data-tag": t, text: `${t} · ${n}`, onclick: () => toggleFilter(t),
    }));
    const extra = [];
    if (S.filter.size) {
      const total = S.widgets.size, shown = [...S.widgets.values()].filter(matchesFilter).length;
      extra.push(h("button", { type: "button", class: "tag-chip", text: "Clear", onclick: () => { S.filter.clear(); refreshView(); } }));
      extra.push(h("span", { class: "tag-status", role: "status", text: `Showing ${shown} of ${total}` }));
    }
    bar.replaceChildren(...chips, ...extra);
  }

  function toggleFilter(tag) {
    if (S.filter.has(tag)) S.filter.delete(tag); else S.filter.add(tag);
    refreshView();
  }

  function toggleGroup(key) {
    if (!S.group.collapsed.delete(key)) S.group.collapsed.add(key);
    saveView();
    refreshView();
  }

  function loadView(id) {
    try {
      const v = JSON.parse(localStorage.getItem(VIEW_KEY + id) || "null");
      const names = Array.isArray(v && v.collapsed) ? v.collapsed.filter(x => typeof x === "string") : [];
      return { on: !!v && v.mode === "tag", collapsed: new Set(names) };
    } catch { return { on: false, collapsed: new Set() }; }
  }

  function saveView() {
    try { localStorage.setItem(VIEW_KEY + S.current, JSON.stringify({ mode: S.group.on ? "tag" : "board", collapsed: [...S.group.collapsed] })); }
    catch { /* not remembered */ }
  }

  function renderViewToggle() {
    $("#viewBoard").setAttribute("aria-pressed", String(!S.group.on));
    $("#viewTag").setAttribute("aria-pressed", String(S.group.on));
  }

  // Switching view resets the pan to the top and keeps the zoom; the stored placements are never touched.
  function setView(on) {
    if (S.group.on === on) return;
    S.group.on = on;
    saveView();
    S.view.y = 8;
    applyView();
    refreshView();
  }

  async function editTags(rec) {
    const text = await ask({
      title: "Edit tags",
      text: "Comma separated, at most 8, lower case. The first tag is the group in the By tag view. Clearing every tag lets agents tag this widget again.",
      input: true, value: tagsOf(rec.w).join(", "), confirm: "Save",
    });
    if (text === null) return;
    const tags = text.split(",").map(t => t.trim()).filter(Boolean);
    const r = await api("PATCH", `/api/canvases/${encodeURIComponent(S.current)}/widgets/${encodeURIComponent(rec.w.id)}`, { tags });
    if (!r.ok) { toast(errorOf(r)); return; }
    // The response is the truth (the server normalises); an empty list is omitted or null there, so default it.
    if (r.data && r.data.widget) { rec.w = { ...rec.w, ...r.data.widget, tags: r.data.widget.tags || [] }; refreshView(); }
  }

  // "updated 5 min ago": the last CONTENT write. A widget stored before the times existed shows nothing (never a 0001 date).
  function relTime(ms) {
    const s = Math.max(0, (Date.now() - ms) / 1000);
    if (s < 60) return "just now";
    const m = s / 60;
    if (m < 60) return `${Math.round(m)} min ago`;
    const hr = m / 60;
    return hr < 48 ? `${Math.round(hr)} h ago` : `${Math.round(hr / 24)} d ago`;
  }

  function renderTimes(rec) {
    const w = rec.w, el = rec.parts.times;
    const updated = w.updatedUtc ? Date.parse(w.updatedUtc) : Number.NaN;
    el.textContent = Number.isFinite(updated) ? `updated ${relTime(updated)}` : "";
    const bits = [];
    if (w.createdUtc) bits.push(`Created ${new Date(w.createdUtc).toLocaleString()}`);
    if (w.updatedUtc) bits.push(`Updated ${new Date(w.updatedUtc).toLocaleString()}`);
    el.title = bits.join(" · ");
  }

  // One interval rewrites only the text of the times lines; clearWidgets stops it.
  function startTick() {
    if (!S.tick) S.tick = setInterval(() => { for (const rec of S.widgets.values()) renderTimes(rec); }, 60000);
  }

  // ---------- widget expiry (ADR 0166 amendment) ----------

  // Remove after: never (the default), or a number of hours. A value the menu does not list (an agent set 5 h) is shown as it is.
  const EXPIRY_CHOICES = [[0, "Keep"], [24, "Remove after 1 day"], [168, "Remove after 7 days"], [720, "Remove after 30 days"]];

  function expiryLabel(hours) {
    if (hours % 24 === 0) return `Remove after ${hours / 24} d`;
    return `Remove after ${hours} h`;
  }

  // "removes in 3 d" / "in 5 h" / "in under an hour" / "due". The server sweeps every 15 minutes, so a past deadline reads "due".
  function untilText(removeAfterUtc) {
    const ms = Date.parse(removeAfterUtc) - Date.now();
    if (!(ms > 0)) return "removal due";
    const hours = ms / 3600000;
    if (hours < 1) return "removes in under an hour";
    if (hours < 48) return `removes in ${Math.round(hours)} h`;
    return `removes in ${Math.round(hours / 24)} d`;
  }

  function renderExpiry(rec) {
    const { expire, expiry } = rec.parts;
    const w = rec.w;
    expire.hidden = w.kind === "question";
    const hours = w.expireAfterHours || 0;
    const choices = EXPIRY_CHOICES.some(([v]) => v === hours) ? EXPIRY_CHOICES : [...EXPIRY_CHOICES, [hours, expiryLabel(hours)]];
    expire.replaceChildren(...choices.map(([v, label]) => h("option", { value: String(v), text: label })));
    expire.value = String(hours);
    const armed = hours > 0 && w.removeAfterUtc;
    expiry.hidden = !armed;
    expiry.textContent = armed ? untilText(w.removeAfterUtc) : "";
    expiry.title = armed ? `Removed automatically after ${hours} h without a content write (${new Date(w.removeAfterUtc).toLocaleString()})` : "";
  }

  async function setExpiry(rec, hours) {
    const r = await api("PATCH", `/api/canvases/${encodeURIComponent(S.current)}/widgets/${encodeURIComponent(rec.w.id)}`, { expireAfterHours: hours });
    if (!r.ok) {
      toast(errorOf(r));
      renderExpiry(rec);
      return;
    }
    if (r.data && r.data.widget) { rec.w = { ...rec.w, ...r.data.widget }; renderExpiry(rec); }
  }

  async function deleteWidget(rec) {
    const yes = await ask({
      title: "Delete this widget?",
      text: `"${rec.w.title || rec.w.kind}" by ${rec.w.authorName}. This cannot be undone.`,
      confirm: "Delete", danger: true,
    });
    if (!yes) return;
    const r = await api("DELETE", `/api/canvases/${encodeURIComponent(S.current)}/widgets/${encodeURIComponent(rec.w.id)}`);
    if (!r.ok) toast(errorOf(r)); else removeWidget(rec.w.id);
  }

  // ---------- author badges ----------

  function hueOf(text) {
    let n = 0;
    for (let i = 0; i < text.length; i++) n = (n * 31 + text.charCodeAt(i)) >>> 0;
    return n % 360;
  }

  // The API sends the author kind as its enum name ("Owner", "Agent", "Chat"); the page compares lower case.
  const kindOf = w => String(w.authorKind || "").toLowerCase();

  // Two agents may share a display name. A name used by more than one author id on this canvas gets a short id
  // suffix, so they stay distinguishable; the full id is always in the tooltip.
  function refreshBadges() {
    const idsByName = new Map();
    for (const { w } of S.widgets.values()) {
      const key = `${kindOf(w)}:${w.authorName}`; // the actor is a label under one key, so it never splits a name
      if (!idsByName.has(key)) idsByName.set(key, new Set());
      idsByName.get(key).add(w.authorId);
    }
    for (const { w, parts } of S.widgets.values()) {
      const kind = kindOf(w);
      const dup = idsByName.get(`${kind}:${w.authorName}`).size > 1;
      const label = kind === "owner" ? "you" : kind;
      const actor = w.actor ? ` / ${w.actor}` : "";
      parts.badge.textContent = `${label} · ${w.authorName}${actor}${dup ? " #" + w.authorId.slice(-4) : ""}`;
      parts.badge.title = `Written by ${kind} "${w.authorName}"${w.actor ? ` as "${w.actor}"` : ""} (${w.authorId})`;
      parts.badge.dataset.kind = kind;
      parts.badge.style.setProperty("--hue", kind === "owner" ? "" : String(hueOf(w.authorId)));
    }
  }

  // ---------- drag and resize ----------

  // Pointer events on the handle itself (captured), snapped to the grid live; the write happens on release.
  function startGesture(ev, rec, handle, mode) {
    if (S.group.on) return;       // the By tag layout is virtual: nothing is dragged, resized or written while grouped
    if (ev.button !== 0) return;
    ev.preventDefault();
    ev.stopPropagation();
    handle.setPointerCapture(ev.pointerId);
    const from = { x: rec.w.x, y: rec.w.y, w: rec.w.w, h: rec.w.h };
    const start = { px: ev.clientX, py: ev.clientY };
    rec.dragging = true;
    rec.el.classList.add("gesture");
    place(rec);

    const move = e => {
      const gx = Math.round((e.clientX - start.px) / S.view.k / COL);
      const gy = Math.round((e.clientY - start.py) / S.view.k / ROW);
      Object.assign(rec.w, mode === "move" ? moved(from, gx, gy) : resized(from, gx, gy));
      place(rec);
    };
    const up = e => {
      handle.removeEventListener("pointermove", move);
      handle.removeEventListener("pointerup", up);
      handle.removeEventListener("pointercancel", up);
      rec.dragging = false;
      rec.el.classList.remove("gesture");
      place(rec);
      const now = { x: rec.w.x, y: rec.w.y, w: rec.w.w, h: rec.w.h };
      if (e.type === "pointercancel" || JSON.stringify(now) === JSON.stringify(from)) { Object.assign(rec.w, from); place(rec); return; }
      void commitPlacement(rec, from, now);
    };
    handle.addEventListener("pointermove", move);
    handle.addEventListener("pointerup", up);
    handle.addEventListener("pointercancel", up);
  }

  const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));
  const moved = (f, gx, gy) => ({ x: clamp(f.x + gx, -MAX_COORD, MAX_COORD), y: clamp(f.y + gy, -MAX_COORD, MAX_COORD) });
  const resized = (f, gx, gy) => ({ w: clamp(f.w + gx, 1, MAX_W), h: clamp(f.h + gy, 1, MAX_H) });

  // Optimistic: the widget already shows the new place. A refused write puts it back.
  async function commitPlacement(rec, before, after) {
    rec.pending++;
    const r = await api("PATCH", `/api/canvases/${encodeURIComponent(S.current)}/widgets/${encodeURIComponent(rec.w.id)}`, after);
    rec.pending--;
    if (!r.ok) {
      toast(errorOf(r));
      if (rec.pending === 0 && !rec.dragging) { Object.assign(rec.w, before); place(rec); growWorld(); }
      return;
    }
    if (rec.pending === 0 && !rec.dragging && r.data && r.data.widget) {
      rec.w = r.data.widget;      // the server's word: it is what a reload will show
      place(rec);
    }
    growWorld();
  }

  // ---------- content ----------

  // A log is appended to as fast as an agent narrates: refetch it at most once a second, with one trailing fetch for what arrived meanwhile.
  function refreshContent(rec) {
    if (rec.w.kind !== "log") { void loadContent(rec); return; }
    if (rec.logTimer) { rec.logDirty = true; return; }
    void loadContent(rec);
    rec.logTimer = setTimeout(() => {
      rec.logTimer = 0;
      if (rec.logDirty) { rec.logDirty = false; refreshContent(rec); }
    }, 1000);
  }

  async function loadContent(rec) {
    const token = ++rec.token;
    const canvasId = S.current;
    rec.contentRev = rec.w.rev;
    let text;
    try {
      const res = await fetch(`/api/canvases/${encodeURIComponent(canvasId)}/widgets/${encodeURIComponent(rec.w.id)}/content`, { credentials: "same-origin" });
      if (!res.ok) throw new Error(String(res.status));
      text = await res.text();
    } catch {
      if (token === rec.token) note(rec.parts.body, "Could not load this widget's content.");
      return;
    }
    if (token !== rec.token || S.current !== canvasId || !S.widgets.has(rec.w.id)) return;   // superseded
    const body = rec.parts.body;
    destroyCharts(body);
    body.replaceChildren();
    try {
      (RENDERERS[rec.w.kind] || renderUnknown)(body, text, rec);
    } catch (err) {
      note(body, "This widget's content could not be shown: " + (err && err.message ? err.message : "invalid content"));
    }
  }

  function note(body, text) { body.replaceChildren(h("p", { class: "w-note", text })); }

  function destroyCharts(body) {
    if (!body || typeof Chart === "undefined" || !Chart.getChart) return;
    for (const c of body.querySelectorAll("canvas")) { const chart = Chart.getChart(c); if (chart) chart.destroy(); }
  }

  const enhance = el => { if (window.Agent42Rich) window.Agent42Rich.enhance(el); };

  // Markdown: the one place agent text becomes HTML, and only after DOMPurify. No images (a tracking pixel is a
  // third-party load nobody asked for), no styles or forms; every link opens in a new tab without a referrer.
  function sanitizeMarkdown(text) {
    const hook = node => {
      if (node.tagName === "A") { node.setAttribute("target", "_blank"); node.setAttribute("rel", "noopener noreferrer"); }
    };
    DOMPurify.addHook("afterSanitizeAttributes", hook);
    try {
      return DOMPurify.sanitize(marked.parse(text || ""), {
        USE_PROFILES: { html: true },
        FORBID_TAGS: ["img", "style", "form", "input", "button", "textarea", "select"],
        FORBID_ATTR: ["style"],
      });
    } finally {
      DOMPurify.removeHook("afterSanitizeAttributes", hook);
    }
  }

  function parseJson(text) {
    try { return JSON.parse(text); } catch { throw new Error("not valid JSON"); }
  }

  const httpUrl = value => {
    try { const u = new URL(String(value)); return u.protocol === "http:" || u.protocol === "https:" ? u : null; } catch { return null; }
  };

  // A sparkline for a metric trend: null when there are fewer than 2 finite points or the range overflows; a constant series is a flat mid-line.
  function sparkline(trend) {
    if (!Array.isArray(trend) || trend.length < 2 || !trend.every(n => typeof n === "number" && Number.isFinite(n))) return null;
    const min = Math.min(...trend), max = Math.max(...trend), range = max - min;
    if (!Number.isFinite(range)) return null;
    const W = 100, H = 30, last = trend.length - 1;
    const pts = trend.map((n, i) => (i / last * W).toFixed(2) + "," + (range === 0 ? H / 2 : H - 2 - (n - min) / range * (H - 4)).toFixed(2));
    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg");
    svg.setAttribute("class", "mt-spark");
    svg.setAttribute("viewBox", "0 0 " + W + " " + H);
    svg.setAttribute("preserveAspectRatio", "none");
    svg.setAttribute("aria-hidden", "true");
    const line = document.createElementNS(ns, "polyline");
    line.setAttribute("points", pts.join(" "));
    line.setAttribute("fill", "none");
    line.setAttribute("vector-effect", "non-scaling-stroke");
    svg.append(line);
    return svg;
  }

  const RENDERERS = {
    markdown(body, text) {
      body.classList.add("md");
      body.innerHTML = sanitizeMarkdown(text);
      enhance(body);
    },

    text(body, text) {
      body.append(h("pre", { class: "w-text", text }));
    },

    status(body, text) {
      const s = parseJson(text);
      const state = ["ok", "warn", "error", "info", "unknown"].includes(s.state) ? s.state : "unknown";
      body.append(
        h("div", { class: "status st-" + state },
          h("span", { class: "dot", "aria-hidden": "true" }),
          h("b", { class: "st-label", text: String(s.label ?? "") }),
          h("span", { class: "st-state", text: state })),
        s.detail ? h("p", { class: "st-detail", text: String(s.detail) }) : null);
    },

    // metric: one headline number (ADR 0166 amendment). Data-driven only: text via textContent, the sparkline is an SVG
    // polyline built with createElementNS from validated finite numbers (the renderer re-checks: a restored or old row is a second path).
    metric(body, text) {
      const m = parseJson(text);
      if (!m || typeof m !== "object" || Array.isArray(m)) throw new Error("a metric is a JSON object");
      const nf = new Intl.NumberFormat();
      const show = v => typeof v === "number" ? (Number.isFinite(v) ? nf.format(v) : "") : String(v ?? "");
      const value = h("div", { class: "mt-value" }, h("span", { class: "mt-num", text: show(m.value) }),
        m.unit ? h("span", { class: "mt-unit", text: String(m.unit) }) : null);
      let delta = null;
      if (typeof m.delta === "number" && Number.isFinite(m.delta)) {
        const dir = m.delta > 0 ? "up" : m.delta < 0 ? "down" : "flat";
        const good = m.good === "down" ? "down" : "up";
        const tone = dir === "flat" ? "mt-flat" : dir === good ? "mt-good" : "mt-bad";
        delta = h("div", { class: "mt-delta " + tone, text: (dir === "up" ? "\u25B2 " : dir === "down" ? "\u25BC " : "\u25AC ") + nf.format(Math.abs(m.delta)) });
      } else if (typeof m.delta === "string" && m.delta) {
        delta = h("div", { class: "mt-delta mt-flat", text: m.delta });
      }
      const spark = sparkline(m.trend);
      body.append(h("div", { class: "metric" }, h("div", { class: "mt-label", text: String(m.label ?? "") }), value, delta, spark));
    },

    // checklist: items with a state (ADR 0166 amendment). Text via textContent; the state maps to a class through a fixed allowlist
    // (unknown renders as todo); the bar width comes from a number the renderer re-checks (a restored or old row is a second path).
    checklist(body, text) {
      const c = parseJson(text);
      if (!c || typeof c !== "object" || Array.isArray(c) || !Array.isArray(c.items)) throw new Error("a checklist is a JSON object with items");
      const GLYPH = { todo: "\u25CB", doing: "\u25D0", done: "\u2713", failed: "\u2715" };
      const items = c.items.filter(i => i && typeof i === "object");
      const stateOf = i => (typeof i.state === "string" && Object.hasOwn(GLYPH, i.state)) ? i.state : "todo";
      const done = items.filter(i => stateOf(i) === "done").length;
      const explicit = typeof c.progress === "number" && Number.isFinite(c.progress) && c.progress >= 0 && c.progress <= 1;
      const frac = explicit ? c.progress : items.length ? done / items.length : 0;
      const label = explicit ? Math.round(c.progress * 100) + "%" : done + "/" + items.length;
      const fill = h("div", { class: "cl-fill" });
      fill.style.width = (frac * 100).toFixed(1) + "%";
      const bar = h("div", { class: "cl-bar", role: "progressbar", "aria-valuemin": "0", "aria-valuemax": "100", "aria-valuenow": String(Math.round(frac * 100)) }, fill);
      const list = h("ul", { class: "cl-list" }, ...items.map(i => {
        const st = stateOf(i);
        return h("li", { class: "cl-item cl-" + st },
          h("span", { class: "cl-glyph", role: "img", "aria-label": st, text: GLYPH[st] }),
          h("span", { class: "cl-body" },
            h("span", { class: "cl-text", text: String(i.text ?? "") }),
            i.note ? h("span", { class: "cl-note", text: String(i.note) }) : null));
      }));
      body.append(h("div", { class: "checklist" },
        c.title ? h("div", { class: "cl-title", text: String(c.title) }) : null,
        h("div", { class: "cl-progress" }, bar, h("span", { class: "cl-count", text: label })),
        list));
    },

    // code: a source snippet or a unified diff (ADR 0166 amendment). Highlighting rides the shared renderer (a pre > code.language-X it
    // highlights), but only for a name hljs knows and never mermaid or chart (those would become a diagram or a chart from agent text):
    // anything else is language-plaintext. A diff is classified here, line by line, and every line is built with textContent.
    code(body, text) {
      const c = parseJson(text);
      if (!c || typeof c !== "object" || Array.isArray(c) || typeof c.code !== "string") throw new Error("code is a JSON object with a language and code");
      const lang = typeof c.language === "string" ? c.language : "text";
      const wrap = h("div", { class: "codew" }, c.filename ? h("div", { class: "cd-file", text: String(c.filename) }) : null);
      body.append(wrap);
      if (lang === "diff") {
        wrap.append(diffView(c.code));
      } else {
        const known = /^[a-z0-9+#-]{1,20}$/.test(lang) && lang !== "mermaid" && lang !== "chart" && typeof hljs !== "undefined" && hljs.getLanguage(lang);
        codeBlock(wrap, known ? lang : "plaintext", c.code);
      }
    },

    // log: one entry per line (ADR 0166 amendment). Each line is its own element via textContent, never innerHTML. The widget body is the
    // scroller: it follows the newest line while it is at the bottom and keeps the reader's place once they scroll up, across the
    // replaceChildren() a refetch does (the scroll state lives on the body, which survives it).
    log(body, text) {
      const follow = body._logTail !== false, top = body._logTop || 0;
      if (!body._logBound) {
        body._logBound = true;
        body.addEventListener("scroll", () => {
          body._logTail = body.scrollHeight - body.scrollTop - body.clientHeight < 24;
          body._logTop = body.scrollTop;
        }, { passive: true });
      }
      const lines = String(text).split("\n");
      if (lines.length && lines[lines.length - 1] === "") lines.pop();
      body.append(h("div", { class: "log", role: "log" }, ...lines.map(l => h("div", { class: "lg-line", text: l }))));
      body.scrollTop = follow ? body.scrollHeight : top;
    },

    url(body, text) {
      const u = httpUrl(text.trim());
      if (!u) { note(body, "Only http and https links are shown."); return; }
      body.append(h("a", { class: "w-link", href: u.href, target: "_blank", rel: "noopener noreferrer", text: u.href }));
    },

    table(body, text) {
      const t = parseJson(text);
      if (!Array.isArray(t.columns) || !Array.isArray(t.rows)) throw new Error("a table needs columns and rows");
      const cell = (tag, v) => h(tag, { text: v === null || v === undefined ? "" : String(v) });
      body.append(h("table", { class: "w-table" },
        h("thead", {}, h("tr", {}, ...t.columns.map(c => cell("th", c)))),
        h("tbody", {}, ...t.rows.map(row => h("tr", {}, ...(Array.isArray(row) ? row : []).map(v => cell("td", v)))))));
    },

    // chart and diagram ride the shared renderer: a code block it turns into a Chart.js canvas / mermaid SVG.
    chart(body, text) { codeBlock(body, "chart", text); },
    diagram(body, text) { codeBlock(body, "mermaid", text); },

    image(body, text, rec) {
      const img = parseJson(text);
      const u = img && typeof img.url === "string" ? new URL(img.url) : null;
      if (u && u.protocol === "https:") {
        body.append(h("img", { class: "w-img", src: u.href, alt: rec.w.title || "image", referrerpolicy: "no-referrer", loading: "lazy", decoding: "async" }));
      } else if (img && img.blobId) {
        // An uploaded image is served by the owner route (sniffed type, nosniff); the blobId itself is never a URL.
        body.append(h("img", { class: "w-img", src: widgetRoute(rec, "image"), alt: rec.w.title || "image", decoding: "async" }));
      } else {
        note(body, "Only https images are shown.");
      }
    },

    // A map is drawn by the SERVER (Google Static Maps, the own key of the owner, ADR 0167): the page fetches the image from the map route and
    // shows it from a blob URL, so it can read the status (409 no key, 429 budget, 502 Google refused). The key never reaches this page.
    map(body, _text, rec) {
      const box = h("div", { class: "w-map" }, h("p", { class: "w-note", text: "Drawing the map\u2026" }));
      body.append(box);
      const ticket = rec.mapTicket = (rec.mapTicket || 0) + 1;
      void drawMap(box, rec, ticket);
    },

    // question: an outside agent asks the OWNER (ADR 0168). The banner names the asker (the key name, never the content) and says the answer is
    // sent to it. Everything is textContent and real controls. The answer carries the widget rev this card was drawn from, so a prompt the agent
    // swapped under the owner is a 409 and a re-render, never an answer to a question they did not read.
    question(body, text, rec) {
      const q = parseJson(text);
      if (!q || typeof q !== "object" || typeof q.prompt !== "string" || (q.type !== "choice" && q.type !== "form")) throw new Error("a question is a JSON object with a prompt and a type");
      const ticket = rec.qTicket = (rec.qTicket || 0) + 1;
      clearTimeout(rec.qTimer);
      const asker = rec.w.authorName || "an agent";
      const card = h("div", { class: "question" },
        h("p", { class: "q-from", text: "Asked by " + asker + ", an outside agent. Your answer is sent to it." }),
        h("p", { class: "q-prompt", text: q.prompt }));
      body.append(card);
      const expires = rec.w.expiresUtc ? Date.parse(rec.w.expiresUtc) : Number.NaN;
      const state = rec.w.questionState === "answered" || rec.w.questionState === "declined" ? rec.w.questionState
        : (Number.isFinite(expires) && Date.now() >= expires ? "expired" : "open");
      if (state !== "open") { void showAnswer(card, q, rec, state, ticket); return; }
      if (Number.isFinite(expires)) {
        card.append(h("p", { class: "q-meta", text: "Expires in " + remaining(expires - Date.now()) + "." }));
        rec.qTimer = setTimeout(() => { if (body.isConnected && ticket === rec.qTicket) refreshContent(rec); }, Math.min(expires - Date.now() + 500, 2147483000));
      }
      card.append(q.type === "choice" ? choiceControls(q, rec) : formControls(q, rec));
    },

    // html runs ONLY inside a sandboxed iframe whose document is the frame route: the response header (CSP sandbox, no
    // allow-same-origin, connect-src none) is the safety, the attribute is the second layer. Never srcdoc, never innerHTML.
    html(body, _text, rec) {
      body.classList.add("framed");
      body.append(h("iframe", {
        class: "w-frame",
        sandbox: "allow-scripts",
        referrerpolicy: "no-referrer",
        title: rec.w.title || "html widget",
        src: widgetRoute(rec, "frame") + `&theme=${document.documentElement.dataset.theme === "light" ? "light" : "dark"}`
          + `&palette=${encodeURIComponent(document.documentElement.dataset.palette || "amber")}`,
      }));
    },
  };

  // /api/canvases/{id}/widgets/{wid}/{frame|image}?rev=N (the revision keeps a replaced image or page from a stale cache).
  const remaining = ms => {
    const m = Math.max(1, Math.round(ms / 60000));
    return m < 90 ? m + " min" : m < 2880 ? Math.round(m / 60) + " h" : Math.round(m / 1440) + " days";
  };

  // The owner answers (or declines). Controls are disabled while the request is in flight. A 409 means the question changed or was answered
  // meanwhile: say so and resubscribe, which redraws every card from the server's state.
  async function sendAnswer(rec, payload, controls) {
    const buttons = controls.querySelectorAll("button, input, select");
    buttons.forEach(b => { b.disabled = true; });
    const r = await api("POST", `/api/canvases/${encodeURIComponent(S.current)}/widgets/${encodeURIComponent(rec.w.id)}/answer`, { rev: rec.w.rev, ...payload });
    if (r.ok && r.data && r.data.widget) { upsert(r.data.widget, true); return; }
    toast(errorOf(r));
    if (r.status === 409) reconnect(S.current, 0);
    else buttons.forEach(b => { b.disabled = false; });
  }

  const declineButton = (rec, controls) => h("button", { class: "btn", type: "button", text: "Decline", onclick: () => sendAnswer(rec, { declined: true }, controls) });

  function choiceControls(q, rec) {
    const controls = h("div", { class: "q-actions" });
    for (const c of Array.isArray(q.choices) ? q.choices : []) {
      controls.append(h("button", { class: "btn primary", type: "button", text: String(c.label ?? c.id), onclick: () => sendAnswer(rec, { answer: String(c.id) }, controls) }));
    }
    controls.append(declineButton(rec, controls));
    return controls;
  }

  function formControls(q, rec) {
    const fields = (Array.isArray(q.fields) ? q.fields : []).map(f => ({ f, input: fieldInput(f) }));
    const form = h("form", { class: "q-form" }, ...fields.map(({ f, input }) =>
      h("label", { class: "q-field" + (f.kind === "bool" ? " q-check" : "") }, f.kind === "bool" ? input : null, String(f.label ?? f.id) + (f.required ? " *" : ""), f.kind === "bool" ? null : input)));
    const send = h("button", { class: "btn primary", type: "submit", text: "Send" });
    form.append(h("div", { class: "q-actions" }, send, declineButton(rec, form)));
    form.addEventListener("submit", ev => {
      ev.preventDefault();
      if (!form.reportValidity()) return;
      const answer = {};
      for (const { f, input } of fields) {
        const v = fieldValue(f, input);
        if (v !== undefined) answer[f.id] = v;
      }
      void sendAnswer(rec, { answer }, form);
    });
    return form;
  }

  function fieldInput(f) {
    let input;
    if (f.kind === "select") {
      input = h("select", {}, h("option", { value: "", text: "—" }), ...(Array.isArray(f.options) ? f.options : []).map(o => h("option", { value: String(o), text: String(o) })));
    } else if (f.kind === "bool") {
      input = h("input", { type: "checkbox" });
    } else if (f.kind === "number") {
      input = h("input", { type: "number", step: "any" });
    } else {
      input = h("input", { type: "text", maxlength: "500" });
    }
    if (f.required && f.kind !== "bool") input.required = true;
    return input;
  }

  function fieldValue(f, input) {
    if (f.kind === "bool") return input.checked;
    if (f.kind === "number") return Number.isNaN(input.valueAsNumber) ? undefined : input.valueAsNumber;
    const v = f.kind === "select" ? input.value : input.value.trim();
    return v === "" ? undefined : v;
  }

  // The read-only result: the answer of the owner, fetched from the owner-only GET (the widget response never carries the answer text).
  async function showAnswer(card, q, rec, state, ticket) {
    const result = h("p", { class: "q-result", text: state === "expired" ? "Expired. Nobody answered in time." : state === "declined" ? "Declined." : "Answered." });
    card.append(result);
    if (state !== "answered") return;
    const r = await api("GET", `/api/canvases/${encodeURIComponent(S.current)}/widgets/${encodeURIComponent(rec.w.id)}/answer`);
    if (ticket !== rec.qTicket || !card.isConnected || !r.ok || !r.data || !r.data.answer) return;
    result.className = "q-result q-answered";
    result.textContent = "Answered: " + answerText(q, r.data.answer);
  }

  function answerText(q, a) {
    if (typeof a.choice === "string") {
      const c = (Array.isArray(q.choices) ? q.choices : []).find(x => x.id === a.choice);
      return String(c ? c.label : a.choice);
    }
    const values = a.values && typeof a.values === "object" ? a.values : {};
    return (Array.isArray(q.fields) ? q.fields : []).filter(f => Object.hasOwn(values, f.id)).map(f => String(f.label ?? f.id) + ": " + String(values[f.id])).join("; ");
  }

  const widgetRoute = (rec, tail) =>
    `/api/canvases/${encodeURIComponent(S.current)}/widgets/${encodeURIComponent(rec.w.id)}/${tail}?rev=${encodeURIComponent(rec.w.rev)}`;

  async function drawMap(box, rec, ticket) {
    let res;
    try { res = await fetch(widgetRoute(rec, "map"), { credentials: "same-origin" }); } catch { res = null; }
    if (ticket !== rec.mapTicket || !box.isConnected) return;
    if (res && res.ok) {
      const img = h("img", { class: "w-img", alt: rec.w.title || "map", decoding: "async" });
      img.onload = () => URL.revokeObjectURL(img.src);
      img.src = URL.createObjectURL(await res.blob());
      box.replaceChildren(img);
      return;
    }
    const status = res ? res.status : 0;
    if (status === 409) {
      box.replaceChildren(h("p", { class: "w-note", text: "Add a Google Maps key to show this map." }),
        h("a", { class: "btn", href: "/?settings=maps", target: "_top", text: "Open Settings" }));
    } else {
      box.replaceChildren(h("p", { class: "w-note", text: status === 429 ? "Too many map requests this hour. Try again later." : "Map unavailable" }));
    }
  }

  function renderUnknown(body) { note(body, "This widget kind is not supported by this page."); }

  // A unified diff: the file headers are recognised only BEFORE the first @@, so a removed line whose text starts with "--" (a SQL or Lua
  // comment, "---...") stays a removed line once a hunk has begun.
  function diffView(source) {
    const lines = source.replace(/\r\n?/g, "\n").split("\n");
    if (lines.length && lines[lines.length - 1] === "") lines.pop();
    let inHunk = false;
    return h("div", { class: "diff", role: "group", "aria-label": "diff" }, ...lines.map(line => {
      let cls = "df-ctx";
      if (line.startsWith("@@")) { inHunk = true; cls = "df-hunk"; }
      else if (!inHunk) cls = "df-meta";
      else if (line.startsWith("+")) cls = "df-add";
      else if (line.startsWith("-")) cls = "df-del";
      return h("div", { class: "df-line " + cls, text: line });
    }));
  }

  function codeBlock(body, lang, text) {
    const code = h("code", { class: "language-" + lang, text });
    body.append(h("pre", {}, code));
    enhance(body);
  }

  // ---------- agents drawer ----------

  const mcpUrl = () => location.origin + "/api/canvas-mcp";

  async function loadAgents() {
    const r = await api("GET", "/api/canvas-agents");
    if (r.ok) S.agents = r.data || []; else toast(errorOf(r));
    renderDrawer();
  }

  function openDrawer() {
    $("#drawer").hidden = false;
    $("#agentsBtn").setAttribute("aria-expanded", "true");
    void loadAgents();
  }

  function closeDrawer() {
    $("#drawer").hidden = true;
    $("#agentsBtn").setAttribute("aria-expanded", "false");
    S.revealed = null;        // a raw key is never kept once the drawer closes
    S.editing = null;
  }

  async function copyText(text, button) {
    try { await navigator.clipboard.writeText(text); button.textContent = "Copied"; }
    catch { button.textContent = "Select and copy"; }
    setTimeout(() => { button.textContent = "Copy"; }, 2500);
  }

  function copyRow(label, value) {
    const input = h("input", { type: "text", readonly: true, value, "aria-label": label });
    input.addEventListener("focus", () => input.select());
    const btn = h("button", { class: "btn", type: "button", text: "Copy" });
    btn.addEventListener("click", () => copyText(value, btn));
    return h("div", { class: "copy-row" }, input, btn);
  }

  // The ready-to-paste setup block (ADR 0166 amendment: agent guide). Built on click from the key already on screen and written to the
  // clipboard only: never logged, stored or sent anywhere. The guide path is public and tenant-free; the host is this page's origin.
  const GUIDE_PATH = "/shared/canvas-agent-guide.md";

  function setupPrompt(key) {
    return [
      "Connect to my Agent42 canvas over MCP (streamable HTTP).",
      "MCP URL: " + mcpUrl(),
      "Header: X-Api-Key: " + key,
      "Keep the key only in your MCP client config; never print, log or store it elsewhere.",
      "Before writing to the canvas, read the guide: " + location.origin + GUIDE_PATH,
      "Then call canvas_list and follow the guide for widget kinds and limits."
    ].join("\n");
  }

  function revealedPanel() {
    const r = S.revealed;
    const setupBtn = h("button", { class: "btn", type: "button", text: "Copy setup prompt" });
    setupBtn.addEventListener("click", async () => {
      try { await navigator.clipboard.writeText(setupPrompt(r.key)); setupBtn.textContent = "Copied"; }
      catch { setupBtn.textContent = "Copy failed"; }
      setTimeout(() => { setupBtn.textContent = "Copy setup prompt"; }, 2500);
    });
    return h("div", { class: "reveal" },
      h("b", { text: `Key for "${r.name}"` }),
      h("p", { class: "muted", text: "Shown once. Copy it now: it cannot be shown again, only replaced with a new key." }),
      copyRow("API key", r.key),
      h("p", { class: "muted", text: "MCP endpoint (streamable HTTP). Send the key in an X-Api-Key header:" }),
      copyRow("MCP URL", mcpUrl()),
      h("p", { class: "muted", text: "Or paste one block into your agent (it holds the key and the guide link):" }),
      setupBtn,
      h("button", { class: "btn", type: "button", text: "I have saved it", onclick: () => { S.revealed = null; renderDrawer(); } }));
  }

  function scopeText(a) {
    if (a.allCanvases) return "all canvases";
    const names = a.canvasIds.map(id => S.canvases.find(c => c.id === id)?.title || "(deleted canvas)");
    return names.length ? names.join(", ") : "no canvases yet";
  }

  function agentCard(a) {
    return h("div", { class: "agent" },
      h("div", { class: "agent-name" }, h("b", { text: a.name }), a.canCreate ? h("span", { class: "tag", text: "can create" }) : null),
      h("div", { class: "muted", text: "Writes to: " + scopeText(a) }),
      h("div", { class: "agent-actions" },
        h("button", { class: "btn", type: "button", text: "Edit", onclick: () => { S.editing = a.id; renderDrawer(); } }),
        h("button", { class: "btn", type: "button", text: "New key", onclick: () => regenerate(a) }),
        h("button", { class: "btn danger", type: "button", text: "Delete", onclick: () => removeAgent(a) })));
  }

  function agentForm() {
    const editing = S.editing === "new" ? null : S.agents.find(a => a.id === S.editing);
    const name = h("input", { type: "text", maxlength: "100", value: editing ? editing.name : "", placeholder: "e.g. Claude Code", "aria-label": "Agent name" });
    const all = h("input", { type: "checkbox", id: "agAll" });
    all.checked = editing ? editing.allCanvases : false;
    const create = h("input", { type: "checkbox", id: "agCreate" });
    create.checked = editing ? editing.canCreate : false;
    const boxes = S.canvases.map(c => {
      const box = h("input", { type: "checkbox", value: c.id });
      box.checked = !!editing && editing.canvasIds.includes(c.id);
      return { box, row: h("label", { class: "check" }, box, h("span", { text: c.title })) };
    });
    const sync = () => boxes.forEach(b => { b.box.disabled = all.checked; });
    all.addEventListener("change", sync);
    sync();

    const save = h("button", { class: "btn primary", type: "button", text: editing ? "Save" : "Create agent" });
    save.addEventListener("click", () => saveAgent(editing, {
      name: name.value.trim(),
      allCanvases: all.checked,
      canvasIds: boxes.filter(b => b.box.checked).map(b => b.box.value),
      canCreate: create.checked,
    }));
    return h("div", { class: "agent-form" },
      h("b", { text: editing ? "Edit agent" : "New agent" }),
      h("label", { class: "field" }, h("span", { text: "Name" }), name),
      h("label", { class: "check" }, all, h("span", { text: "All canvases (including ones created later)" })),
      h("div", { class: "grants", role: "group", "aria-label": "Canvases this agent may write to" },
        ...(boxes.length ? boxes.map(b => b.row) : [h("p", { class: "muted", text: "No canvases yet." })])),
      h("label", { class: "check" }, create, h("span", { text: "May create new canvases" })),
      h("div", { class: "agent-actions" }, save,
        h("button", { class: "btn", type: "button", text: "Cancel", onclick: () => { S.editing = null; renderDrawer(); } })));
  }

  function renderDrawer() {
    const body = $("#drawerBody");
    const kids = [];
    if (S.revealed) kids.push(revealedPanel());
    if (S.editing) kids.push(agentForm());
    else kids.push(h("button", { class: "btn primary", type: "button", text: "+ New agent", onclick: () => { S.editing = "new"; renderDrawer(); } }));
    kids.push(h("p", { class: "muted", text: "A canvas agent is an outside tool (Claude Code, a build bot) that writes widgets with its own key. Deleting an agent revokes its key at once." }));
    if (S.agents.length) kids.push(...S.agents.map(agentCard));
    else kids.push(h("p", { class: "muted", text: "No agents yet." }));
    body.replaceChildren(...kids);
  }

  async function saveAgent(existing, spec) {
    if (!spec.name) { toast("Give the agent a name."); return; }
    const r = existing
      ? await api("PATCH", `/api/canvas-agents/${encodeURIComponent(existing.id)}`, spec)
      : await api("POST", "/api/canvas-agents", spec);
    if (!r.ok) { toast(errorOf(r)); return; }
    S.editing = null;
    if (r.data.apiKey) S.revealed = { name: r.data.agent.name, key: r.data.apiKey };
    await loadAgents();
  }

  async function regenerate(a) {
    const yes = await ask({
      title: "Replace this key?",
      text: `The current key for "${a.name}" stops working immediately. Anything using it must be given the new one.`,
      confirm: "Replace key", danger: true,
    });
    if (!yes) return;
    const r = await api("POST", `/api/canvas-agents/${encodeURIComponent(a.id)}/regenerate-key`);
    if (!r.ok) { toast(errorOf(r)); return; }
    S.revealed = { name: r.data.agent.name, key: r.data.apiKey };
    await loadAgents();
  }

  async function removeAgent(a) {
    const yes = await ask({
      title: "Delete this agent?",
      text: `"${a.name}" loses access at once. Widgets it already wrote stay on the canvas.`,
      confirm: "Delete", danger: true,
    });
    if (!yes) return;
    const r = await api("DELETE", `/api/canvas-agents/${encodeURIComponent(a.id)}`);
    if (!r.ok) { toast(errorOf(r)); return; }
    if (S.revealed && S.revealed.name === a.name) S.revealed = null;
    await loadAgents();
  }

  // ---------- share link (ADR 0166 MR-D) ----------

  // A read-only link anyone can open without signing in. html and image widgets stay OUT of it unless the owner ticks the
  // box: an html widget is code an outside agent wrote, an image is a load from an address it chose, and both would be shown
  // to a stranger on this app's own domain (a lookalike page, a tracking pixel).
  const SHARE_WARNING = "Html widgets run code an outside agent wrote, and image widgets load from addresses an agent chose. "
    + "On a public link that lets a stranger be shown a lookalike login page or be tracked by an image, under this app's domain. "
    + "Tick this only for links you give to people you trust.";

  function closeShare() {
    $("#sharePanel").hidden = true;
    $("#shareBtn").setAttribute("aria-expanded", "false");
    S.share = null;
  }

  async function openShare() {
    if (!S.current) return;
    $("#sharePanel").hidden = false;
    $("#shareBtn").setAttribute("aria-expanded", "true");
    const id = S.current;
    const r = await api("GET", `/api/canvases/${encodeURIComponent(id)}/share`);
    if (S.current !== id || $("#sharePanel").hidden) return;
    if (!r.ok) { toast(errorOf(r)); closeShare(); return; }
    S.share = r.data;
    renderShare();
  }

  // PUT /share is the one write for enabling and for the switch (the token stays when it is already shared).
  async function saveShare(enabled, includeHtmlAndImages) {
    const r = await api("PUT", `/api/canvases/${encodeURIComponent(S.current)}/share`, { enabled, includeHtmlAndImages });
    if (!r.ok) { toast(errorOf(r)); renderShare(); return; }
    S.share = r.data;
    renderShare();
  }

  async function rotateShare() {
    const yes = await ask({
      title: "Make a new link?",
      text: "The current link stops working at once. Anyone you gave it to needs the new one.",
      confirm: "New link", danger: true,
    });
    if (!yes) return;
    const r = await api("POST", `/api/canvases/${encodeURIComponent(S.current)}/share/rotate`);
    if (!r.ok) { toast(errorOf(r)); return; }
    S.share = r.data;
    renderShare();
  }

  async function stopShare() {
    const yes = await ask({
      title: "Stop sharing?",
      text: "The link stops working at once. You can share the canvas again later, with a new link.",
      confirm: "Stop sharing", danger: true,
    });
    if (!yes) return;
    await saveShare(false, false);
  }

  function renderShare() {
    const share = S.share || { enabled: false, url: null, includeHtmlAndImages: false };
    const include = h("input", { type: "checkbox", id: "shareInclude" });
    include.checked = !!share.includeHtmlAndImages;
    const kids = [
      h("p", { class: "muted", text: share.enabled
        ? "Anyone with this link can view the canvas, read-only, without signing in. The page refreshes itself every few seconds."
        : "Create a link anyone can open without signing in. They can look but not change anything, and see the widgets as they update." }),
    ];
    if (share.enabled) kids.push(copyRow("Share link", share.url));
    kids.push(
      h("label", { class: "check" }, include, h("span", { text: "Include html and image widgets" })),
      h("p", { class: "warn-note", text: SHARE_WARNING }));
    if (share.enabled) {
      include.addEventListener("change", () => saveShare(true, include.checked));
      kids.push(h("div", { class: "agent-actions" },
        h("button", { class: "btn", type: "button", text: "New link", onclick: rotateShare }),
        h("button", { class: "btn danger", type: "button", text: "Stop sharing", onclick: stopShare })));
    } else {
      kids.push(h("div", { class: "agent-actions" },
        h("button", { class: "btn primary", type: "button", text: "Create link", onclick: () => saveShare(true, include.checked) })));
    }
    $("#shareBody").replaceChildren(...kids);
  }

  // ---------- widget history (ADR 0166 amendment) ----------

  // The last few versions of a widget's content, kept by the server for the OWNER only (never in the share view, never visible
  // to an agent). Restore writes an old version back as a NEW revision by the owner: nothing is rewound, so the version it
  // replaces stays in this list. Everything here is textContent; an old version is shown as plain text in a <pre>.
  const enc = encodeURIComponent;
  const historyPath = (id, tail) => `/api/canvases/${enc(S.current)}/widgets/${enc(id)}/history${tail || ""}`;
  const fmtSize = n => (n >= 1024 ? `${(n / 1024).toFixed(1)} KB` : `${n} B`);

  function closeHistory() {
    $("#historyPanel").hidden = true;
    S.history = null;
  }

  async function openHistory(rec) {
    S.history = { id: rec.w.id, rows: null };
    $("#historyPanel").hidden = false;
    $("#historyTitle").textContent = "History: " + (rec.w.title || rec.w.kind);
    $("#historyBody").replaceChildren(h("p", { class: "muted", text: "Loading…" }));
    await loadHistory();
  }

  async function loadHistory() {
    const open = S.history;
    if (!open) return;
    const r = await api("GET", historyPath(open.id));
    if (S.history !== open) return;
    if (!r.ok) { toast(errorOf(r)); closeHistory(); return; }
    open.rows = r.data || [];
    renderHistory();
  }

  const whoText = (kind, name) => {
    const k = String(kind).toLowerCase();
    return `${k === "owner" ? "you" : k} · ${name}`;
  };

  function renderHistory() {
    const open = S.history, rec = open && S.widgets.get(open.id);
    if (!rec || !open.rows) { closeHistory(); return; }
    const kids = [
      h("p", { class: "muted", text: "Restoring writes an old version back as a new revision by you. The version it replaces stays in this list, "
        + "and only the most recent versions are kept." }),
      h("div", { class: "hist-row hist-current" },
        h("div", { class: "hist-meta" },
          h("b", { text: `Current · revision ${rec.w.rev}` }),
          h("span", { class: "muted", text: fmtSize(rec.w.contentBytes) }),
          h("span", { class: "tag", text: whoText(rec.w.authorKind, rec.w.authorName) }))),
    ];
    if (!open.rows.length) kids.push(h("p", { class: "muted", text: "No earlier versions are kept for this widget yet." }));
    for (const row of open.rows) kids.push(historyRow(rec, row));
    $("#historyBody").replaceChildren(...kids);
  }

  function historyRow(rec, row) {
    const when = row.whenUtc && !row.whenUtc.startsWith("0001") ? new Date(row.whenUtc).toLocaleString() : "unknown time";
    const preview = h("pre", { class: "hist-preview", hidden: true });
    const actions = h("div", { class: "agent-actions" });
    if (rec.w.kind !== "image") {
      const show = h("button", { class: "btn", type: "button", text: "Preview" });
      show.addEventListener("click", () => togglePreview(row, preview, show));
      actions.append(show);
    }
    actions.append(h("button", { class: "btn primary", type: "button", text: "Restore", onclick: () => restoreRevision(rec, row) }));
    return h("div", { class: "hist-row", "data-rev": row.rev },
      h("div", { class: "hist-meta" },
        h("b", { text: `Revision ${row.rev}` }),
        h("span", { class: "muted", text: `${fmtSize(row.bytes)} · ${when}` }),
        h("span", { class: "tag", "data-kind": String(row.authorKind).toLowerCase(), text: whoText(row.authorKind, row.authorName) })),
      actions, preview);
  }

  async function togglePreview(row, pre, button) {
    if (!pre.hidden) { pre.hidden = true; button.textContent = "Preview"; return; }
    const id = S.history && S.history.id;
    let text;
    try {
      const res = await fetch(historyPath(id, `/${row.rev}/content`), { credentials: "same-origin" });
      if (!res.ok) throw new Error(String(res.status));
      text = await res.text();
    } catch {
      toast("This version has no text preview.");
      return;
    }
    pre.textContent = text.length > 4000 ? text.slice(0, 4000) + "\n…" : text;
    pre.hidden = false;
    button.textContent = "Hide";
  }

  async function restoreRevision(rec, row) {
    const yes = await ask({
      title: `Restore revision ${row.rev}?`,
      text: `It is written back as a new revision by you. The current content (revision ${rec.w.rev}) stays in history.`,
      confirm: "Restore",
    });
    if (!yes) return;
    const r = await api("POST", historyPath(rec.w.id, `/${row.rev}/restore`));
    if (!r.ok) { toast(errorOf(r)); return; }
    toast(`Restored revision ${row.rev}.`);
    if (r.data && r.data.widget && S.widgets.has(rec.w.id)) upsert(r.data.widget, true);
    await loadHistory();
  }

  // ---------- boot ----------

  async function boot() {
    if (typeof marked !== "undefined") {
      marked.setOptions({ gfm: true, breaks: true });
      if (window.Agent42Rich) marked.use({ extensions: window.Agent42Rich.mathExtensions });
    }
    initViewport();
    applyView();
    initChrome();
    $("#newBtn").onclick = createCanvas;
    $("#emptyNew").onclick = createCanvas;
    $("#renameBtn").onclick = renameCanvas;
    $("#retentionSelect").onchange = setRetention;
    $("#deleteBtn").onclick = deleteCanvas;
    $("#agentsBtn").onclick = () => { closeNav(); $("#drawer").hidden ? openDrawer() : closeDrawer(); };
    $("#drawerClose").onclick = closeDrawer;
    $("#viewBoard").onclick = () => setView(false);
    $("#viewTag").onclick = () => setView(true);
    $("#shareBtn").onclick = () => ($("#sharePanel").hidden ? openShare() : closeShare());
    $("#shareClose").onclick = closeShare;
    $("#historyClose").onclick = closeHistory;
    document.addEventListener("keydown", e => {
      if (e.key !== "Escape" || $("#dlg").open) return;
      if ($("#moreMenu").open) closeMenu();
      else if (document.body.classList.contains("nav-open")) closeNav();
      else if (!$("#historyPanel").hidden) closeHistory();
      else if (!$("#drawer").hidden) closeDrawer();
      else if (!$("#sharePanel").hidden) closeShare();
    });
    window.addEventListener("pagehide", closeStream);

    const ok = await loadCanvases();
    void loadUsage();
    // /canvas/?canvas={id} is the link the MCP tools hand out: it opens that canvas (a gone one is dropped by the stream).
    // /canvas/?c={id}&w={widgetId} is the link a chat writes (ADR 0166 amendment); ?canvas= stays for the MCP links.
    const query = new URLSearchParams(location.search);
    const linked = query.get("c") || query.get("canvas");
    S.focusId = linked ? query.get("w") : null;
    const first = linked ? { id: linked } : S.canvases.find(c => c.id === recall()) || S.canvases[0];
    renderPicker();
    if (ok && first) openCanvas(first.id);
    else if (!ok) $("#emptyText").textContent = "Could not load your canvases.";
  }

  void boot();
})();
