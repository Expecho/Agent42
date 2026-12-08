/* Agent 42 — web search settings (ADR 0157). A per-user list in Preferences: the order and enable toggle of Tavily, Firecrawl,
   Exa and SearXNG, each keyed provider's own write-only API key, and the Claude hosted-search switch.

   Every change saves at once (a PUT of the whole order, or a key PUT/DELETE) and the response is the new view, so the screen
   always shows what the server holds. The key field is write-only: the server only says whether a key is set (and whether
   the operator has one as a fallback), so the field is always empty and a typed key is sent once and cleared. */

import { webSearchAnyUrlInput, webSearchHostedInput, webSearchList, webSearchStatus } from "./dom.js";

const labels = { tavily: "Tavily", firecrawl: "Firecrawl", exa: "Exa", searxng: "SearXNG" };
let view = null;

export async function loadWebSearch() {
  try {
    const res = await fetch("/api/web-search");
    if (!res.ok) return;
    view = await res.json();
    render();
  } catch { /* silo may be unreachable; the list refreshes on next open */ }
}

function say(text) {
  webSearchStatus.textContent = text;
  webSearchStatus.hidden = !text;
}

// Sends a request and adopts the response as the new view; a refusal (400) shows the server's text and reloads.
async function change(url, method, body) {
  say("");
  try {
    const res = await fetch(url, {
      method,
      headers: body ? { "Content-Type": "application/json" } : undefined,
      body: body ? JSON.stringify(body) : undefined,
    });
    if (!res.ok) {
      say((await res.text()) || "That change was refused.");
      await loadWebSearch();
      return;
    }
    view = await res.json();
    render();
  } catch {
    say("Couldn't reach the server. Nothing was changed.");
  }
}

function saveSettings(order) {
  return change("/api/web-search", "PUT", {
    order: order.map((p) => ({ provider: p.provider, enabled: p.enabled })),
    hostedClaude: webSearchHostedInput.checked,
    anyPublicUrl: webSearchAnyUrlInput.checked,
  });
}

function move(index, delta) {
  const order = view.order.map((p) => ({ ...p }));
  const target = index + delta;
  if (target < 0 || target >= order.length) return;
  [order[index], order[target]] = [order[target], order[index]];
  return saveSettings(order);
}

function toggle(index, enabled) {
  const order = view.order.map((p) => ({ ...p }));
  order[index].enabled = enabled;
  return saveSettings(order);
}

function statusText(p) {
  if (!p.keyed) return p.active ? "no key needed" : "off";
  if (!p.enabled) return "off";
  if (p.hasKey) return "using your key";
  if (p.operatorKey) return "using the server's key";
  return "no key: skipped";
}

function button(text, label, disabled, onClick) {
  const btn = document.createElement("button");
  btn.type = "button";
  btn.className = "provider-row__action";
  btn.textContent = text;
  btn.setAttribute("aria-label", label);
  btn.disabled = disabled;
  btn.addEventListener("click", onClick);
  return btn;
}

function keyControls(p) {
  const wrap = document.createElement("div");
  wrap.className = "websearch-row__key";
  const input = document.createElement("input");
  input.type = "password";
  input.className = "agent-form__input";
  input.autocomplete = "off";
  input.placeholder = p.hasKey ? "key saved: type to replace" : "API key";
  input.setAttribute("aria-label", `${labels[p.provider]} API key`);
  const save = document.createElement("button");
  save.type = "button";
  save.className = "agent-form__btn";
  save.textContent = "Save key";
  save.addEventListener("click", () => {
    const apiKey = input.value.trim();
    input.value = "";
    if (apiKey) void change(`/api/web-search/keys/${p.provider}`, "PUT", { apiKey });
  });
  wrap.append(input, save);
  if (p.hasKey) {
    const remove = document.createElement("button");
    remove.type = "button";
    remove.className = "agent-form__btn";
    remove.textContent = "Remove key";
    remove.addEventListener("click", () => change(`/api/web-search/keys/${p.provider}`, "DELETE"));
    wrap.append(remove);
  }
  return wrap;
}

function row(p, index, count) {
  const li = document.createElement("li");
  li.className = "provider-row websearch-row";
  li.dataset.provider = p.provider;

  const enabled = document.createElement("input");
  enabled.type = "checkbox";
  enabled.className = "agent-form__checkbox";
  enabled.checked = p.enabled;
  enabled.setAttribute("aria-label", `Use ${labels[p.provider]}`);
  enabled.addEventListener("change", () => toggle(index, enabled.checked));

  const meta = document.createElement("div");
  meta.className = "provider-row__meta";
  const name = document.createElement("span");
  name.className = "provider-row__name";
  name.textContent = `${index + 1}. ${labels[p.provider] ?? p.provider}`;
  const sub = document.createElement("span");
  sub.className = "provider-row__sub";
  sub.textContent = statusText(p);
  meta.append(name, sub);

  const moves = document.createElement("div");
  moves.className = "websearch-row__move";
  moves.append(
    button("↑", `Move ${labels[p.provider]} up`, index === 0, () => move(index, -1)),
    button("↓", `Move ${labels[p.provider]} down`, index === count - 1, () => move(index, 1)),
  );

  li.append(enabled, meta, moves);
  if (p.keyed) li.append(keyControls(p));
  return li;
}

function render() {
  webSearchList.innerHTML = "";
  for (const [index, p] of view.order.entries()) webSearchList.appendChild(row(p, index, view.order.length));
  webSearchHostedInput.checked = view.hostedClaude;
  webSearchAnyUrlInput.checked = view.anyPublicUrl === true;
  if (view.searxngForcedOn) say("SearXNG is kept on because none of the other providers has a key.");
}

export function wireWebSearch() {
  webSearchHostedInput.addEventListener("change", () => view && saveSettings(view.order));
  webSearchAnyUrlInput.addEventListener("change", () => view && saveSettings(view.order));
}
