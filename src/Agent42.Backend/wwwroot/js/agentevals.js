/* Agent 42 — a stored agent's evals (ADR 0172): the Evals tab of the agent dialog. Test cases (one prompt, N repeats,
   deterministic checks on the tool-call trajectory and the answer) saved on the agent and run on demand against a
   throwaway conversation. Imported by agents.js, which opens it with the agent and wires it once. Every server string
   reaches the page through textContent: cases carry the owner's prompts and a trajectory carries tool arguments. */

import {
  agentEvalsAddBtn, agentEvalsEditor, agentEvalsEstimate, agentEvalsList, agentEvalsResults, agentEvalsRunBtn,
  agentEvalsSection, agentEvalsStatus, agentEvalsUnsaved,
} from "./dom.js";

// Which inputs each assertion kind reads: [tool, value, number].
const KIND_FIELDS = {
  toolCalled: [1, 0, 0],
  toolNotCalled: [1, 0, 0],
  toolOrder: [0, 1, 0],
  toolArgContains: [1, 1, 0],
  maxToolCalls: [0, 0, 1],
  answerContains: [0, 1, 0],
  answerNotContains: [0, 1, 0],
  answerMatches: [0, 1, 0],
  answerIsJson: [0, 0, 0],
  maxOutputTokens: [0, 0, 1],
};

let agentId = null;
let cases = [];
let limits = { maxRunsPerRequest: 30, maxRepeats: 5 };
let kinds = Object.keys(KIND_FIELDS);
let running = false;

const endpoint = (suffix = "") => `/api/agents/${encodeURIComponent(agentId)}/evals${suffix}`;

function setStatus(text) {
  agentEvalsStatus.textContent = text;
}

const runsOf = (c) => c.repeats ?? 1;

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function button(label, onClick) {
  const b = el("button", "agent-form__btn", label);
  b.type = "button";
  b.addEventListener("click", onClick);
  return b;
}

function describe(a) {
  const parts = [a.kind];
  if (a.tool) parts.push(a.tool);
  if (a.value) parts.push(`"${a.value}"`);
  if (a.number !== null && a.number !== undefined) parts.push(String(a.number));
  return parts.join(" ");
}

function syncRunControls() {
  const total = cases.reduce((n, c) => n + runsOf(c), 0);
  agentEvalsRunBtn.disabled = running || cases.length === 0 || total > limits.maxRunsPerRequest;
  agentEvalsEstimate.textContent = cases.length === 0
    ? ""
    : `${total} run${total === 1 ? "" : "s"} (cases x repeats), each a full agent turn with its tool calls. A research agent runs a judge loop, so each of its runs costs several model calls. Web search and page reading are not stopped and cost real money.`
      + (total > limits.maxRunsPerRequest ? ` A request runs at most ${limits.maxRunsPerRequest}.` : "");
  agentEvalsAddBtn.disabled = running;
}

function renderList() {
  agentEvalsList.replaceChildren();
  if (cases.length === 0) {
    agentEvalsList.append(el("li", "agent-evals__empty", "No eval cases yet."));
  }

  for (const c of cases) {
    const row = el("li", "agent-evals__case");
    row.append(el("strong", "", c.name));
    row.append(el("span", "agent-evals__meta", ` · ${c.assertions?.length ?? 0} check(s) · ×${runsOf(c)}`));
    row.append(el("p", "agent-evals__prompt", c.prompt));
    for (const a of c.assertions ?? []) row.append(el("code", "agent-evals__check", describe(a)));
    if (c.allowTools?.length) {
      row.append(el("p", "agent-form__note agent-form__note--error",
        "Runs for real: this case lets the agent use " + c.allowTools.join(", ") + "."));
    }
    const actions = el("div", "agent-webhook__actions");
    actions.append(
      button("Run", () => run(c.id)),
      button("Edit", () => openEditor(c)),
      button("Delete", () => persist(cases.filter((x) => x.id !== c.id), "Case deleted.")));
    row.append(actions);
    agentEvalsList.append(row);
  }
  syncRunControls();
}

async function load() {
  if (!agentId) return;
  try {
    const res = await fetch(endpoint());
    if (!res.ok) return;
    const body = await res.json();
    cases = body.cases ?? [];
    limits = body.limits ?? limits;
    kinds = body.assertionKinds ?? kinds;
    renderList();
  } catch {
    /* silo unreachable — the panel keeps what it showed */
  }
}

// Called from openAgentDialog, and again from saveAgent once a new agent has its id.
export function openEvalsPanel(id) {
  agentId = id ?? null;
  cases = [];
  agentEvalsUnsaved.hidden = !!agentId;
  agentEvalsSection.hidden = !agentId;
  agentEvalsEditor.replaceChildren();
  agentEvalsResults.replaceChildren();
  setStatus("");
  renderList();
  void load();
}

async function persist(next, okText) {
  try {
    const res = await fetch(endpoint(), {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ cases: next }),
    });
    if (!res.ok) {
      setStatus(res.status === 400 ? await res.text() : "Couldn't save the eval cases.");
      return false;
    }
    cases = await res.json();
    setStatus(okText);
    renderList();
    return true;
  } catch {
    setStatus("Couldn't save the eval cases.");
    return false;
  }
}

function assertionRow(initial) {
  const row = el("div", "agent-evals__assertion");
  const kind = el("select", "agent-form__input");
  for (const k of kinds) {
    const o = el("option", "", k);
    o.value = k;
    kind.append(o);
  }
  kind.value = initial?.kind ?? kinds[0];
  const tool = el("input", "agent-form__input");
  tool.placeholder = "tool name";
  tool.value = initial?.tool ?? "";
  const value = el("input", "agent-form__input");
  value.placeholder = "text, pattern or a,b,c";
  value.value = initial?.value ?? "";
  const number = el("input", "agent-form__input");
  number.type = "number";
  number.min = "0";
  number.placeholder = "number";
  number.value = initial?.number ?? "";
  const remove = button("Remove", () => row.remove());

  const sync = () => {
    const [t, v, n] = KIND_FIELDS[kind.value] ?? [0, 0, 0];
    tool.hidden = !t;
    value.hidden = !v;
    number.hidden = !n;
  };
  kind.addEventListener("change", sync);
  sync();

  row.append(kind, tool, value, number, remove);
  row.read = () => {
    const [t, v, n] = KIND_FIELDS[kind.value] ?? [0, 0, 0];
    return {
      kind: kind.value,
      tool: t ? tool.value.trim() : null,
      value: v ? value.value : null,
      number: n && number.value !== "" ? Number(number.value) : null,
    };
  };
  return row;
}

function openEditor(existing) {
  agentEvalsEditor.replaceChildren();
  const form = el("div", "agent-evals__editor");
  const name = el("input", "agent-form__input");
  name.placeholder = "case name";
  name.maxLength = 120;
  name.value = existing?.name ?? "";
  const prompt = el("textarea", "agent-form__input");
  prompt.placeholder = "the prompt to send";
  prompt.rows = 3;
  prompt.maxLength = 4096;
  prompt.value = existing?.prompt ?? "";
  const repeats = el("input", "agent-form__input");
  repeats.type = "number";
  repeats.min = "1";
  repeats.max = String(limits.maxRepeats);
  repeats.value = existing?.repeats ?? 1;
  const assertions = el("div", "agent-evals__assertions");
  for (const a of existing?.assertions ?? []) assertions.append(assertionRow(a));
  const allow = el("textarea", "agent-form__input");
  allow.placeholder = "optional: one mcp:{server}, mcp:{server}:{tool} or skill:{name} key per line";
  allow.rows = 2;
  allow.value = (existing?.allowTools ?? []).join("\n");

  const submit = async () => {
    const edited = {
      id: existing?.id ?? "",
      name: name.value.trim(),
      prompt: prompt.value,
      repeats: Number(repeats.value) || 1,
      assertions: [...assertions.children].map((r) => r.read()),
      allowTools: allow.value.split("\n").map((s) => s.trim()).filter(Boolean),
    };
    const next = existing ? cases.map((c) => (c.id === existing.id ? edited : c)) : [...cases, edited];
    if (await persist(next, "Case saved.")) agentEvalsEditor.replaceChildren();
  };

  form.append(
    el("span", "agent-form__label", "// name"), name,
    el("span", "agent-form__label", "// prompt"), prompt,
    el("span", "agent-form__label", "// repeats"), repeats,
    el("span", "agent-form__label", "// checks"), assertions,
    button("Add check", () => assertions.append(assertionRow())),
    el("span", "agent-form__label", "// extra tools this case may use"), allow,
    el("p", "agent-form__note",
      "By default an eval runs without MCP tools, memory, push and past chats. A key listed here is only honoured if the agent itself has it, and an MCP tool then runs for real: it can send mail or change tickets."),
    button("Save case", submit),
    button("Cancel", () => agentEvalsEditor.replaceChildren()));
  agentEvalsEditor.append(form);
  name.focus();
}

function renderTrace(trace) {
  const details = el("details", "agent-evals__trace");
  details.append(el("summary", "", "First failing run"));
  for (const reason of trace.reasons ?? []) details.append(el("p", "agent-form__note agent-form__note--error", reason));
  for (const call of trace.toolCalls ?? []) {
    details.append(el("code", "agent-evals__check", `${call.name}(${call.input ?? ""}) → ${call.result ?? ""}`));
  }
  details.append(el("pre", "agent-evals__answer", trace.answer ?? ""));
  return details;
}

function renderReport(report) {
  agentEvalsResults.replaceChildren();
  for (const c of report.cases ?? []) {
    const row = el("li", "agent-evals__result");
    const verdict = c.failures === 0 && c.errors === 0 ? "pass" : c.failures > 0 ? "fail" : "error";
    row.classList.add(`agent-evals__result--${verdict}`);
    row.append(el("strong", "", c.name));
    row.append(el("span", "agent-evals__meta",
      ` · ${c.passes}/${c.runs} passed${c.errors ? ` · ${c.errors} errored (${c.errorReason ?? "error"})` : ""}`));
    for (const t of c.assertions ?? []) {
      row.append(el("code", "agent-evals__check",
        `${describe(t.assertion)}: ${t.passes} pass, ${t.fails} fail${t.refused ? `, ${t.refused} refused` : ""}`));
    }
    for (const note of c.notes ?? []) row.append(el("p", "agent-form__note", note));
    if (c.firstFailure) row.append(renderTrace(c.firstFailure));
    agentEvalsResults.append(row);
  }
}

async function run(caseId) {
  if (!agentId || running) return;
  running = true;
  syncRunControls();
  agentEvalsResults.replaceChildren();
  setStatus("Running…");
  try {
    const res = await fetch(endpoint("/run"), {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(caseId ? { caseId } : {}),
    });
    if (!res.ok) {
      setStatus(res.status === 400 || res.status === 409 ? await res.text() : "Couldn't run the evals.");
      return;
    }
    renderReport(await res.json());
    setStatus("Done.");
  } catch {
    setStatus("Couldn't run the evals.");
  } finally {
    running = false;
    syncRunControls();
  }
}

export function wireEvals() {
  agentEvalsAddBtn.addEventListener("click", () => openEditor(null));
  agentEvalsRunBtn.addEventListener("click", () => run(null));
}
