/* Agent 42 — Settings > Apps (ADR 0182): review, approve, test and delete the user's own apps, and set their secrets.
   Everything an app or its builder wrote is put on the page with textContent only: it is unreviewed text. */

import { appsList, appsSecrets, appsStatus, tabApps } from "./dom.js";
import { refreshToolCatalog } from "./tools.js";

function say(text) {
  appsStatus.textContent = text;
  appsStatus.hidden = !text;
}

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function button(label, onClick) {
  const node = el("button", "agent-form__btn", label);
  node.type = "button";
  node.addEventListener("click", onClick);
  return node;
}

async function call(method, url, body) {
  try {
    return await fetch(url, {
      method,
      headers: body ? { "Content-Type": "application/json" } : undefined,
      body: body ? JSON.stringify(body) : undefined,
    });
  } catch { return null; }
}

async function refused(res) {
  if (!res) return "Couldn't reach the server. Nothing was changed.";
  return (await res.text()) || "That change was refused.";
}

// A plain longest-common-subsequence line diff. Both sides are at most 32 KB.
export function lineDiff(before, after) {
  const a = before.split("\n");
  const b = after.split("\n");
  const length = Array.from({ length: a.length + 1 }, () => new Array(b.length + 1).fill(0));
  for (let i = a.length - 1; i >= 0; i--) {
    for (let j = b.length - 1; j >= 0; j--) {
      length[i][j] = a[i] === b[j] ? length[i + 1][j + 1] + 1 : Math.max(length[i + 1][j], length[i][j + 1]);
    }
  }
  const lines = [];
  let i = 0;
  let j = 0;
  while (i < a.length || j < b.length) {
    if (i < a.length && j < b.length && a[i] === b[j]) { lines.push(`  ${a[i]}`); i++; j++; }
    else if (j < b.length && (i === a.length || length[i][j + 1] >= length[i + 1][j])) { lines.push(`+ ${b[j]}`); j++; }
    else { lines.push(`- ${a[i]}`); i++; }
  }
  return lines.join("\n");
}

function block(title, text) {
  const details = el("details", "apps__block");
  details.append(el("summary", "", title), el("pre", "apps__code", text));
  return details;
}

function facts(version) {
  return [
    `Secrets it gets: ${version.secretNames.join(", ") || "none"}`,
    `Direct packages (each may pull in more that aren't listed): ${version.packages.join(", ") || "none"}`,
    `Input: ${version.inputSchema || "not described"}`,
  ].map((line) => el("p", "agent-form__note", line));
}

async function decide(name, verb, hash) {
  const res = await call("POST", `/api/apps/${encodeURIComponent(name)}/${verb}`, { hash });
  const problem = res?.ok ? "" : await refused(res);
  await loadApps();
  say(problem || (verb === "approve" ? `Approved. Tick "${name}" under Tools in a chat to use it.` : "Rejected."));
  if (res?.ok) await refreshToolCatalog();
}

function pendingSection(app) {
  const { pending, approved } = app;
  const section = el("div", "apps__version");
  section.append(el("p", "apps__state", approved ? "A change is waiting for your review" : "Waiting for your review"),
    el("p", "agent-form__note", pending.description), ...facts(pending));
  section.append(
    block(approved ? "Code changes" : "Code", approved ? lineDiff(approved.code, pending.code) : pending.code),
    block(approved ? "Test changes" : "Tests", approved ? lineDiff(approved.tests, pending.tests) : pending.tests),
    block("Test output", pending.testOutput));
  const actions = el("div", "agent-form__actions");
  actions.append(button("Approve", () => void decide(app.name, "approve", pending.hash)),
    button("Reject", () => void decide(app.name, "reject", pending.hash)));
  section.append(actions);
  return section;
}

async function runTest(name, input, output) {
  output.hidden = false;
  output.textContent = "Running…";
  const res = await call("POST", `/api/apps/${encodeURIComponent(name)}/test`, { input });
  if (!res?.ok) { output.textContent = await refused(res); return; }
  const r = await res.json();
  output.textContent = [`${r.status} (exit ${r.exitCode})`, r.output, r.error].filter(Boolean).join("\n");
}

function approvedSection(app) {
  const section = el("div", "apps__version");
  section.append(el("p", "apps__state", "Approved"), el("p", "agent-form__note", app.approved.description),
    ...facts(app.approved), block("Code", app.approved.code), block("Tests", app.approved.tests));
  const input = el("input", "agent-form__input");
  input.placeholder = "Input for a test run";
  input.setAttribute("aria-label", `Test input for ${app.name}`);
  const output = el("pre", "apps__code apps__output");
  output.hidden = true;
  const row = el("div", "websearch-row__key");
  row.append(input, button("Test (uses your real secrets)", () => void runTest(app.name, input.value, output)));
  section.append(row, output);
  return section;
}

async function deleteApp(name) {
  const res = await call("DELETE", `/api/apps/${encodeURIComponent(name)}`);
  await loadApps();
  say(res?.ok ? `Deleted ${name}.` : await refused(res));
  if (res?.ok) await refreshToolCatalog();
}

function appCard(app) {
  const card = el("li", "apps__app");
  card.dataset.app = app.name;
  const head = el("div", "providers__head");
  head.append(el("strong", "", app.name), button("Delete", () => void deleteApp(app.name)));
  card.append(head);
  if (app.buildError) card.append(el("p", "apps__state", "The last build failed"), block("Build output", app.buildError));
  if (app.pending) card.append(pendingSection(app));
  if (app.approved) card.append(approvedSection(app));
  return card;
}

async function saveSecret(name, input) {
  const res = await call("PUT", `/api/app-secrets/${encodeURIComponent(name)}`, { value: input.value });
  input.value = "";
  if (!res?.ok) { say(await refused(res)); return; }
  await loadApps();
  say(`Saved ${name}.`);
}

async function removeSecret(name) {
  const res = await call("DELETE", `/api/app-secrets/${encodeURIComponent(name)}`);
  if (!res?.ok) { say(await refused(res)); return; }
  await loadApps();
  say(`Removed ${name}.`);
}

function secretRow(name, saved) {
  const row = el("div", "websearch-row__key");
  const label = el("span", "provider-row__sub", `${name || "New secret"}${name ? (saved ? " (saved)" : " (not set)") : ""}`);
  const nameInput = el("input", "agent-form__input");
  nameInput.placeholder = "NAME";
  nameInput.setAttribute("aria-label", "Secret name");
  nameInput.hidden = !!name;
  const value = el("input", "agent-form__input");
  value.type = "password";
  value.autocomplete = "off";
  value.placeholder = "value";
  value.setAttribute("aria-label", `Value of ${name || "the new secret"}`);
  row.append(label, nameInput, value, button("Save", () => void saveSecret(name || nameInput.value.trim(), value)));
  if (saved) row.append(button("Remove", () => void removeSecret(name)));
  return row;
}

export async function loadApps() {
  say("");
  const res = await call("GET", "/api/apps");
  // 404: apps are switched off on this server, so there is no tab to show.
  tabApps.hidden = res?.status === 404;
  if (!res?.ok) return;
  const { apps, secretNames } = await res.json();
  appsList.replaceChildren(...apps.map(appCard));
  if (apps.length === 0) appsList.append(el("li", "providers__empty", "No apps yet. Ask a chat to build one."));
  const wanted = apps.flatMap((a) => [...(a.pending?.secretNames ?? []), ...(a.approved?.secretNames ?? [])]);
  const names = [...new Set([...secretNames, ...wanted])].sort();
  appsSecrets.replaceChildren(...names.map((n) => secretRow(n, secretNames.includes(n))), secretRow("", false));
}
