/* Agent 42 — single-agent background runs (ADR 0165). The composer's "run in background" toggle: when it is on,
   send() hands the prompt to startBackgroundRun() instead of streaming it. The server runs it as an ordinary chat
   turn in its OWN new conversation, and posts only the result back into this chat, with one notification.

   One-shot on purpose: the toggle turns itself off after a successful start, so the next message streams as normal.
   A feature module reachable from main.js (composition root, ADR 0041). */

import { ephemeral } from "./agents.js";
import { pendingAttachments } from "./attachments.js";
import { autosize } from "./composer.js";
import { activeAgentId, activeId, selectConversation } from "./conversations.js";
import { bgBtn, emptyState, input, modelSelect, thread } from "./dom.js";
import { refreshConversations } from "./sidebar.js";
import { scrollToBottom } from "./thread.js";

let armed = false;

/** True while the composer's "run in background" toggle is on. */
export function backgroundArmed() {
  return armed;
}

function setArmed(on) {
  armed = on;
  bgBtn.setAttribute("aria-pressed", on ? "true" : "false");
  bgBtn.classList.toggle("is-on", on);
  input.placeholder = on ? "Describe the job to run in the background…" : "Transmit a prompt…";
}

// A status line in the thread. Not a `.msg`: rendered messages are 1:1 with history turns (renderTurns), and the
// recovery logic counts them, so a note of ours must never look like one.
function addRow(text, { runId = null, isError = false } = {}) {
  emptyState.style.display = "none";
  const row = document.createElement("div");
  row.className = "bgrun" + (isError ? " is-error" : "");
  row.setAttribute("role", "status");
  const label = document.createElement("span");
  label.className = "bgrun__text";
  label.textContent = text;
  row.appendChild(label);
  if (runId) {
    const open = document.createElement("button");
    open.type = "button";
    open.className = "bgrun__open";
    open.textContent = "Open";
    open.addEventListener("click", () => void selectConversation(runId));
    row.appendChild(open);
  }
  thread.appendChild(row);
  scrollToBottom();
  return row;
}

async function serverError(res) {
  const body = await res.json().catch(() => null);
  return body?.error ?? `HTTP ${res.status}`;
}

/**
 * Starts the run. Returns true when the server accepted it (the composer is then cleared and the toggle turned off);
 * on any refusal the prompt stays in the composer, so nothing the user typed is lost.
 */
export async function startBackgroundRun(prompt) {
  if (ephemeral) {
    addRow("A background run is saved as its own chat, so it can't be incognito.", { isError: true });
    return false;
  }
  if (!prompt) {
    addRow("Describe the job to run in the background.", { isError: true });
    return false;
  }
  if (pendingAttachments.length > 0) {
    addRow("Attachments can't go to a background run yet. Remove them, or turn off run in background.", { isError: true });
    return false;
  }

  bgBtn.disabled = true;
  try {
    // The origin is this chat, but only once it holds something: a chat with no turns has no stored conversation to deliver into.
    const hasHistory = thread.querySelector(".msg") !== null;
    const res = await fetch("/api/chat/background", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        message: prompt,
        originConversationId: hasHistory ? activeId : null,
        model: activeAgentId != null ? null : (modelSelect.value || null),
      }),
    });
    if (!res.ok) {
      addRow(`Couldn't start the background run: ${await serverError(res)}`, { isError: true });
      return false;
    }
    const started = await res.json();
    input.value = "";
    autosize();
    setArmed(false);
    addRow(hasHistory
      ? "Running in the background. The result will land in this chat, and you'll get a notification."
      : "Running in the background. You'll get a notification when it's done.", { runId: started.conversationId });
    void refreshConversations();
    return true;
  } catch (err) {
    addRow(`Couldn't start the background run: ${err.message ?? err}`, { isError: true });
    return false;
  } finally {
    bgBtn.disabled = false;
  }
}

export function wireBackground() {
  bgBtn.addEventListener("click", () => setArmed(!armed));
}
