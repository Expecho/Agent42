/* Agent 42 — the Google Maps key in Settings (ADR 0167 amendment, moved here from the /canvas/ drawer). The user's own key for
   map widgets. Write-only: the server answers { hasKey } and never the key, so the only place a key ever exists in this page is
   the password input while it is being typed, and it is cleared the moment it is sent. */

import { mapsKeyInput, mapsKeyRemoveBtn, mapsKeySaveBtn, mapsKeyState, mapsKeyStatus, mapsKeyTestBtn } from "./dom.js";

function say(text) {
  mapsKeyStatus.textContent = text;
  mapsKeyStatus.hidden = !text;
}

function render(hasKey) {
  mapsKeyState.textContent = hasKey ? "saved" : "not set";
  mapsKeySaveBtn.textContent = hasKey ? "Replace key" : "Save key";
  mapsKeyTestBtn.hidden = !hasKey;
  mapsKeyRemoveBtn.hidden = !hasKey;
}

async function call(method, url) {
  try {
    return await fetch(url, {
      method,
      headers: method === "PUT" ? { "Content-Type": "application/json" } : undefined,
      body: method === "PUT" ? JSON.stringify({ apiKey: mapsKeyInput.value.trim() }) : undefined,
    });
  } catch { return null; }
}

export async function loadMaps() {
  say("");
  mapsKeyInput.value = "";
  const res = await call("GET", "/api/maps-key");
  if (res?.ok) render((await res.json()).hasKey === true);
}

async function save() {
  say("");
  if (!mapsKeyInput.value.trim()) { say("Paste your Google Maps API key first."); return; }
  const res = await call("PUT", "/api/maps-key");
  mapsKeyInput.value = "";
  if (!res) { say("Couldn't reach the server. Nothing was changed."); return; }
  if (!res.ok) { say(res.status === 400 ? "Give an API key of at most 512 characters." : "That change was refused."); return; }
  render((await res.json()).hasKey === true);
  say("Key saved.");
}

async function remove() {
  say("");
  const res = await call("DELETE", "/api/maps-key");
  if (res?.ok) { render((await res.json()).hasKey === true); say("Key removed."); } else say("That change was refused.");
}

async function test() {
  say("Drawing a test map…");
  const res = await call("POST", "/api/maps-key/test");
  if (!res?.ok) { say("The test could not run."); return; }
  const r = await res.json();
  say(r.ok ? "The key works: a test map was drawn."
    : r.reason === "no-key" ? "No key is saved."
    : `Google refused the key or the request (${r.reason}). Check that the Maps Static API is enabled and the key restrictions allow it.`);
}

export function wireMaps() {
  mapsKeySaveBtn.addEventListener("click", () => void save());
  mapsKeyRemoveBtn.addEventListener("click", () => void remove());
  mapsKeyTestBtn.addEventListener("click", () => void test());
}
