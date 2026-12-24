// Public read-only canvas viewer (ADR 0166, MR-D). Loads a shared canvas by the token in the URL fragment and POLLS its
// snapshot. When the snapshot says `live: true` (the operator turned on Canvas:ShareLive:Enabled, ADR 0166 live share
// amendment) it also tries a server-sent-events stream and applies the deltas by revision; polling stays the floor, and the page
// falls back to it on any error, a 404 or 429, a stream silent for 10 s, or a resnapshot, and stays on polling after two failed
// attempts. Self-contained like viewer.js and fleet-viewer.js: it depends on nothing from the authenticated app, makes no write,
// and the polls send no cookie (an EventSource on the same origin may; the public routes ignore it).
//
// Agent-authored content is UNTRUSTED. It is set as textContent everywhere, except markdown, which goes only through
// DOMPurify.sanitize(marked.parse(...)). html and image widgets appear only when the server includes them in the snapshot
// (the owner's switch); html runs ONLY inside a sandboxed iframe (scripts allowed, never the same origin) whose document is the public frame
// route, never inline markup.
//
// Every API URL below is a literal starting /api/share/canvas/ so EasyAuthExclusionTests can check it against the
// excludedPaths matcher. Don't assemble one by concatenation.
(function () {
  "use strict";

  const COLUMNS = 12, COL = 72, ROW = 36, INSET = 4;
  const MIN_SCALE = 0.25;   // the smallest the world is shrunk to; a wider board scrolls horizontally instead
  const POLL_MS = 5000, MAX_BACKOFF_MS = 60000, RATE_LIMITED_MS = 30000;
  const LIVE_FIRST_EVENT_MS = 10000, LIVE_STALL_MS = 40000, LIVE_MAX_FAILURES = 2, LIVE_QUICK_CLOSE_MS = 5000;

  const $ = (id) => document.getElementById(id);
  const stage = $("stage");
  const world = $("world");
  const sizer = $("sizer");
  const stateEl = $("viewerState");
  const head = $("viewerHead");
  const titleEl = $("viewerTitle");
  const metaEl = $("viewerMeta");

  // The token rides the URL fragment (never sent on the page navigation). A malformed percent-escape leaves it empty.
  const token = (() => {
    try { return decodeURIComponent((location.hash || "").replace(/^#/, "").trim()); } catch { return ""; }
  })();
  const enc = encodeURIComponent(token);

  const snapshotUrl = () => `/api/share/canvas/${enc}`;
  const eventsUrl = () => `/api/share/canvas/${enc}/events`;
  const widgetUrl = (id, tail) => `/api/share/canvas/${enc}/widgets/${encodeURIComponent(id)}/${tail}`;

  if (typeof marked !== "undefined") {
    marked.setOptions({ gfm: true, breaks: true });
    if (window.Agent42Rich) marked.use({ extensions: window.Agent42Rich.mathExtensions });
  }

  const S = {
    rev: -1,
    includes: null,
    widgets: new Map(),   // widget id -> { w, el, body, contentRev, token }
    origin: { x: 0, y: 0 },   // grid position of the bounding box's top-left corner (set by layout())
    failures: 0,
    stopped: false,
    polling: false,
    timer: null,
    es: null,             // the open EventSource, or null while polling
    esTimer: null,        // the first-event watchdog
    esOpenedAt: 0,
    liveFailures: 0,      // failed or abandoned streams; at LIVE_MAX_FAILURES the page polls for the rest of its life
  };

  // Element builder. Text is always textContent; there is no HTML path.
  function h(tag, props, ...kids) {
    const el = document.createElement(tag);
    for (const [k, v] of Object.entries(props || {})) {
      if (v === undefined || v === null || v === false) continue;
      if (k === "class") el.className = v;
      else if (k === "text") el.textContent = v;
      else if (v === true) el.setAttribute(k, "");
      else el.setAttribute(k, v);
    }
    for (const kid of kids) if (kid) el.append(kid);
    return el;
  }

  function showState(message) {
    stateEl.textContent = message;
    stateEl.hidden = !message;
  }

  // ---------- polling ----------

  const backoff = () => Math.min(MAX_BACKOFF_MS, POLL_MS * 2 ** Math.min(S.failures++, 4));

  function schedule(ms) {
    clearTimeout(S.timer);
    if (S.stopped || document.hidden) return;
    S.timer = setTimeout(poll, ms);
  }

  async function poll() {
    if (S.stopped || S.polling) return;
    S.polling = true;
    let next = POLL_MS;
    try {
      // credentials "omit": the page needs no cookie, and sends none.
      const res = await fetch(snapshotUrl(), { cache: "no-store", credentials: "omit", referrerPolicy: "no-referrer" });
      if (res.status === 404) {
        stop("This link was revoked or doesn't exist.");
        return;
      }
      if (res.status === 429) {
        S.failures++;
        const retry = Number(res.headers.get("Retry-After")) * 1000;
        next = Math.max(RATE_LIMITED_MS, Number.isFinite(retry) ? retry : 0);
        showState("Too many requests. Pausing for a moment.");
      } else if (!res.ok) {
        next = backoff();
        showState("Something went wrong loading this canvas. Retrying.");
      } else {
        const snapshot = await res.json();
        S.failures = 0;
        showState("");
        if (snapshot.rev !== S.rev || snapshot.includesHtmlAndImages !== S.includes) apply(snapshot);
        if (snapshot.live === true) startLive();
      }
    } catch {
      next = backoff();
      showState("Couldn't reach the server. Retrying.");
    } finally {
      S.polling = false;
      if (!S.stopped && !S.es) schedule(next);
    }
  }

  // ---------- live (server-sent events) ----------

  function startLive() {
    if (S.es || S.stopped || document.hidden || S.liveFailures >= LIVE_MAX_FAILURES || typeof EventSource === "undefined") return;
    clearTimeout(S.timer);
    const es = new EventSource(eventsUrl());
    S.es = es;
    S.esOpenedAt = Date.now();
    armWatchdog(LIVE_FIRST_EVENT_MS);
    // The server sends a named "ping" every ~15 s (EventSource never exposes comment lines), so ANY event, ping included, proves
    // the stream is alive; silence for LIVE_STALL_MS means a dead socket the browser has not noticed, and the page polls again.
    es.addEventListener("ping", () => armWatchdog(LIVE_STALL_MS));
    es.addEventListener("snapshot", (e) => { showState(""); onLive(e, apply); });
    for (const name of ["widget-added", "widget-updated", "widget-moved"]) es.addEventListener(name, (e) => onLive(e, applyWidget));
    es.addEventListener("widget-removed", (e) => onLive(e, applyRemoved));
    es.addEventListener("canvas-renamed", (e) => onLive(e, applyRenamed));
    // The server asks for a fresh snapshot (stream aged out, fell behind, or the link's switch changed). Not a failure unless it
    // happens right after opening, which would be a loop.
    es.addEventListener("resnapshot", () => leaveLive(Date.now() - S.esOpenedAt < LIVE_QUICK_CLOSE_MS));
    es.onerror = () => leaveLive(true);
  }

  function armWatchdog(ms) {
    clearTimeout(S.esTimer);
    S.esTimer = setTimeout(() => leaveLive(true), ms);
  }

  // Drops the stream and returns to polling (an immediate poll, which re-opens the stream when the page may still use it).
  function leaveLive(failed) {
    closeLive();
    if (failed) S.liveFailures++;
    if (!S.stopped && !document.hidden) void poll();
  }

  function closeLive() {
    clearTimeout(S.esTimer);
    if (S.es) { S.es.close(); S.es = null; }
  }

  function onLive(event, handler) {
    armWatchdog(LIVE_STALL_MS);
    let data;
    try { data = JSON.parse(event.data); } catch { leaveLive(true); return; }
    handler(data);
  }

  // A delta at or below the revision on screen is already there (the server also drops those it sent before the snapshot).
  function applyWidget(d) {
    if (d.rev <= S.rev || !d.widget) return;
    S.rev = d.rev;
    const rec = S.widgets.get(d.widget.id);
    upsert(d.widget, !rec || rec.contentRev !== d.widget.rev);
    layout();
  }

  function applyRemoved(d) {
    if (d.rev <= S.rev) return;
    S.rev = d.rev;
    removeWidget(d.widgetId);
    layout();
  }

  function applyRenamed(d) {
    if (d.rev <= S.rev) return;
    S.rev = d.rev;
    titleEl.textContent = d.title || "Canvas";
    document.title = (d.title || "Canvas") + " — Agent 42";
  }

  // A revoked link also removes what was shown: the content is no longer the viewer's to keep on screen.
  function stop(message) {
    S.stopped = true;
    clearTimeout(S.timer);
    closeLive();
    for (const rec of [...S.widgets.values()]) removeWidget(rec.w.id);
    head.hidden = true;
    showState(message);
  }

  // No polling while the tab is hidden; coming back refreshes at once.
  document.addEventListener("visibilitychange", () => {
    if (document.hidden) { clearTimeout(S.timer); closeLive(); }
    else if (!S.stopped) { clearTimeout(S.timer); void poll(); }
  });

  // ---------- applying a snapshot ----------

  function apply(snapshot) {
    const widgetsChanged = snapshot.includesHtmlAndImages !== S.includes;
    S.rev = snapshot.rev;
    S.includes = snapshot.includesHtmlAndImages;
    titleEl.textContent = snapshot.title || "Canvas";
    document.title = (snapshot.title || "Canvas") + " — Agent 42";
    metaEl.textContent = snapshot.includesHtmlAndImages
      ? "Includes html and image widgets written by outside agents."
      : "html and image widgets are hidden on this link.";
    head.hidden = false;

    const seen = new Set(snapshot.widgets.map((w) => w.id));
    for (const id of [...S.widgets.keys()]) if (!seen.has(id)) removeWidget(id);
    for (const w of snapshot.widgets) {
      const rec = S.widgets.get(w.id);
      upsert(w, widgetsChanged || !rec || rec.contentRev !== w.rev);
    }
    layout();
  }

  function removeWidget(id) {
    const rec = S.widgets.get(id);
    if (!rec) return;
    destroyCharts(rec.body);
    rec.el.remove();
    S.widgets.delete(id);
  }

  // Tags and the last content write (ADR 0166 amendment). Agent text: textContent only, no filter or grouping on this page.
  function relTime(ms) {
    const s = Math.max(0, (Date.now() - ms) / 1000);
    if (s < 60) return "just now";
    const m = s / 60;
    if (m < 60) return `${Math.round(m)} min ago`;
    const hr = m / 60;
    return hr < 48 ? `${Math.round(hr)} h ago` : `${Math.round(hr / 24)} d ago`;
  }

  function renderTimes(rec) {
    const w = rec.w;
    const updated = w.updatedUtc ? Date.parse(w.updatedUtc) : Number.NaN;
    rec.times.textContent = Number.isFinite(updated) ? `updated ${relTime(updated)}` : "";
    const bits = [];
    if (w.createdUtc) bits.push(`Created ${new Date(w.createdUtc).toLocaleString()}`);
    if (w.updatedUtc) bits.push(`Updated ${new Date(w.updatedUtc).toLocaleString()}`);
    rec.times.title = bits.join(" · ");
  }

  function renderTagsAndTimes(rec) {
    rec.tags.replaceChildren(...(Array.isArray(rec.w.tags) ? rec.w.tags : []).map(t => h("span", { class: "tag-chip", text: t })));
    renderTimes(rec);
  }

  let tick = null;
  function startTick() {
    if (!tick) tick = setInterval(() => { for (const rec of S.widgets.values()) renderTimes(rec); }, 60000);
  }

  function upsert(w, refetch) {
    let rec = S.widgets.get(w.id);
    if (!rec) {
      const title = h("span", { class: "w-title" });
      const kind = h("span", { class: "w-kind" });
      const tags = h("span", { class: "w-tags" });
      const times = h("span", { class: "w-times" });
      const badge = h("span", { class: "w-badge" });
      const body = h("div", { class: "w-body" });
      const el = h("section", { class: "widget", "data-widget": w.id, "data-kind": w.kind },
        h("div", { class: "w-head" }, title, kind, tags, times, badge), body);
      rec = { w, el, body, title, kind, tags, times, badge, contentRev: -1, token: 0 };
      S.widgets.set(w.id, rec);
      world.append(el);
      startTick();
    }
    rec.w = w;
    renderTagsAndTimes(rec);
    rec.title.textContent = w.title || w.kind;
    rec.kind.textContent = w.kind;
    // The author is a display name and a kind only; the server sends no author id.
    const authorKind = String(w.authorKind || "agent").toLowerCase();
    rec.badge.textContent = `${authorKind} · ${w.authorName}`;
    rec.badge.dataset.kind = authorKind;
    position(rec);
    if (refetch) refreshContent(rec);
  }

  // Widgets sit anywhere on an unbounded board (negative x/y included), so every widget is drawn relative to the bounding
  // box's top-left corner (S.origin, set by layout()): nothing ends up at a negative offset inside the stage.
  function position(rec) {
    const w = rec.w, s = rec.el.style;
    s.left = (w.x - S.origin.x) * COL + INSET + "px";
    s.top = (w.y - S.origin.y) * ROW + INSET + "px";
    s.width = w.w * COL - INSET * 2 + "px";
    s.height = w.h * ROW - INSET * 2 + "px";
    s.zIndex = String(1 + (w.z || 0));
  }

  // The world is the bounding box of the widgets (at least the 12-column strip wide), scaled to fit the stage (never up, never
  // below MIN_SCALE): beyond that floor the stage scrolls horizontally, so a far-away widget stays reachable and readable.
  function layout() {
    let x0 = 0, y0 = 0, x1 = COLUMNS, y1 = 4;
    if (S.widgets.size) {
      x0 = Infinity; y0 = Infinity; x1 = -Infinity; y1 = -Infinity;
      for (const { w } of S.widgets.values()) {
        x0 = Math.min(x0, w.x); y0 = Math.min(y0, w.y);
        x1 = Math.max(x1, w.x + w.w); y1 = Math.max(y1, w.y + w.h + 1);
      }
      x1 = Math.max(x1, x0 + COLUMNS);
    }
    S.origin = { x: x0, y: y0 };
    for (const rec of S.widgets.values()) position(rec);
    const width = (x1 - x0) * COL, height = (y1 - y0) * ROW;
    const k = Math.min(1, Math.max(MIN_SCALE, stage.clientWidth / width));
    world.style.width = width + "px";
    world.style.height = height + "px";
    world.style.transform = `scale(${k})`;
    // The sizer is the scaled box: a transform does not shrink a scroll container's extent, so the sizer defines it (and clips the world).
    sizer.style.width = Math.ceil(width * k) + "px";
    sizer.style.height = Math.ceil(height * k) + "px";
    stage.style.height = Math.ceil(height * k) + (width * k > stage.clientWidth ? 16 : 0) + "px";
  }
  window.addEventListener("resize", layout);

  // ---------- content ----------

  function note(body, text) { body.replaceChildren(h("p", { class: "w-note", text })); }

  function destroyCharts(body) {
    if (!body || typeof Chart === "undefined" || !Chart.getChart) return;
    for (const c of body.querySelectorAll("canvas")) { const chart = Chart.getChart(c); if (chart) chart.destroy(); }
  }

  const enhance = (el) => { if (window.Agent42Rich) window.Agent42Rich.enhance(el); };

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
    const ticket = ++rec.token;
    rec.contentRev = rec.w.rev;
    const body = rec.body;

    // An html widget has no text to fetch: its page is the frame route, in a sandboxed iframe.
    if (rec.w.kind === "html") {
      destroyCharts(body);
      body.replaceChildren();
      RENDERERS.html(body, "", rec);
      return;
    }

    let text;
    try {
      const res = await fetch(widgetUrl(rec.w.id, "content"), { cache: "no-store", credentials: "omit", referrerPolicy: "no-referrer" });
      if (!res.ok) throw new Error(String(res.status));
      text = await res.text();
    } catch {
      if (ticket === rec.token) note(body, "Could not load this widget's content.");
      return;
    }
    if (ticket !== rec.token || !S.widgets.has(rec.w.id)) return;   // superseded or gone
    destroyCharts(body);
    body.replaceChildren();
    body.classList.remove("md", "framed");
    try {
      (RENDERERS[rec.w.kind] || renderUnknown)(body, text, rec);
    } catch (err) {
      note(body, "This widget's content could not be shown: " + (err && err.message ? err.message : "invalid content"));
    }
  }

  // Markdown: the one place agent text becomes HTML, and only after DOMPurify. No images (a tracking pixel is a third-party
  // load nobody asked for), no styles or forms; every link opens in a new tab without a referrer.
  function sanitizeMarkdown(text) {
    const hook = (node) => {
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

  const httpUrl = (value) => {
    try { const u = new URL(String(value)); return u.protocol === "http:" || u.protocol === "https:" ? u : null; } catch { return null; }
  };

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
    body.append(h("pre", {}, h("code", { class: "language-" + lang, text })));
    enhance(body);
  }

  async function drawMap(box, rec, ticket) {
    let res;
    try {
      res = await fetch(widgetUrl(rec.w.id, "map") + `?rev=${encodeURIComponent(rec.w.rev)}`, { credentials: "omit", referrerPolicy: "no-referrer" });
    } catch { res = null; }
    if (ticket !== rec.mapTicket || !box.isConnected) return;
    if (res && res.ok) {
      const img = h("img", { class: "w-img", alt: rec.w.title || "map", decoding: "async" });
      img.onload = () => URL.revokeObjectURL(img.src);
      img.src = URL.createObjectURL(await res.blob());
      box.replaceChildren(img);
      return;
    }
    box.replaceChildren(h("p", { class: "w-note", text: res && res.status === 429 ? "Too many map requests. Try again later." : "Map unavailable" }));
  }

  function renderUnknown(body) { note(body, "This widget kind is not supported by this page."); }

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
        h("thead", {}, h("tr", {}, ...t.columns.map((c) => cell("th", c)))),
        h("tbody", {}, ...t.rows.map((row) => h("tr", {}, ...(Array.isArray(row) ? row : []).map((v) => cell("td", v)))))));
    },

    // chart and diagram ride the shared renderer: a code block it turns into a Chart.js canvas / mermaid SVG.
    chart(body, text) { codeBlock(body, "chart", text); },
    diagram(body, text) { codeBlock(body, "mermaid", text); },

    // Only present when the owner ticked the switch. An https URL is a third-party load (no referrer); an uploaded image is
    // served by the public image route (sniffed type, nosniff), and the blobId itself is never a URL.
    image(body, text, rec) {
      const img = parseJson(text);
      const u = img && typeof img.url === "string" ? httpUrl(img.url) : null;
      if (u && u.protocol === "https:") {
        body.append(h("img", { class: "w-img", src: u.href, alt: rec.w.title || "image", referrerpolicy: "no-referrer", loading: "lazy", decoding: "async" }));
      } else if (img && img.blobId) {
        body.append(h("img", {
          class: "w-img", alt: rec.w.title || "image", decoding: "async", referrerpolicy: "no-referrer",
          src: widgetUrl(rec.w.id, "image") + `?rev=${encodeURIComponent(rec.w.rev)}`,
        }));
      } else {
        note(body, "Only https images are shown.");
      }
    },

    // Only present when the owner ticked the switch. Drawn by the server with the key of the owner (ADR 0167); the key is in no payload
    // of this page. Fetched, not an <img src>, so a refusal can be told from an image: no key shows a neutral placeholder.
    map(body, _text, rec) {
      const box = h("div", { class: "w-map" }, h("p", { class: "w-note", text: "Drawing the map\u2026" }));
      body.append(box);
      const ticket = rec.mapTicket = (rec.mapTicket || 0) + 1;
      void drawMap(box, rec, ticket);
    },

    // The response header (CSP sandbox, no same-origin grant, connect-src none) is the safety, the attribute a second layer.
    html(body, _text, rec) {
      body.classList.add("framed");
      body.append(h("iframe", {
        class: "w-frame",
        sandbox: "allow-scripts",
        referrerpolicy: "no-referrer",
        title: rec.w.title || "html widget",
        src: widgetUrl(rec.w.id, "frame") + `?rev=${encodeURIComponent(rec.w.rev)}`
          + `&theme=${document.documentElement.dataset.theme === "dark" ? "dark" : "light"}&palette=amber`,
      }));
    },
  };

  // ---------- boot ----------

  if (!token) {
    showState("This link is missing its token.");
  } else {
    showState("Loading…");
    void poll();
  }
})();
