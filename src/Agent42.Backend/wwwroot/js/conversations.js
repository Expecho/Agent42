/* Agent 42 — conversation switching. Split out of app.js (ADR 0041). */

import { lockPicker, setIncognito, unlockPicker } from "./agents.js";
import { renderArtifactCards, syncArtifactsButton } from "./artifacts.js";
import { renderMcpAppCards } from "./mcpapps.js";
import { clearPendingAttachments } from "./attachments.js";
import { cacheGet, cachePut } from "./cache.js";
import { input, newChatBtn } from "./dom.js";
import { closeDrawer } from "./drawer.js";
import { syncMessageActions } from "./editfork.js";
import { applyDefaultModel, setModel } from "./models.js";
import { profile } from "./profile.js";
import { attachToRunningTurn, detachPassive, isPassiveAttach, send, streaming, voice } from "./send.js";
import { loadSharedState } from "./sharedstate.js";
import { setTopbarShare } from "./sharelinks.js";
import { conversations, renderSidebar } from "./sidebar.js";
import { addAgentImage, addCopyButton, addMessage, clearThread, fillUserBubble, renderContinueNotice, replayToolCalls, scrollToBottom, setAgentMarkdown, setEmptyVisible, setThreadLoading } from "./thread.js";
import { allToolKeys, setChatTools } from "./tools.js";

export let activeId = crypto.randomUUID();
// The agent id to *bind*, sent on the wire only on the first turn of a freshly started
// agent chat, then cleared. Kept distinct from activeAgentId so a resumed agent chat never
// re-resolves (and rebinds against) a possibly-deleted agent.
export let pendingAgentId = null;
// The agent id of the current chat (fresh or resumed). Drives the picker lock + label only.
export let activeAgentId = null;
// The agent kind of the current chat ("research", "copilot", or null for a plain or ordinary agent chat). Set with
// activeAgentId. The composer reads it: a copilot chat takes no documents.
export let activeAgentKind = null;
export async function selectConversation(id) {
  closeDrawer();
  if (id === activeId) return;
  if (streaming) {
    // A turn this page only WATCHES (ADR 0153) must not pin the user to the conversation; one it sent still does.
    if (!isPassiveAttach()) return;
    detachPassive();
    await new Promise((resolve) => setTimeout(resolve, 0)); // let the attach's finally release `streaming`
  }
  voice.stop(); // exit hands-free mode when switching chats (ADR 0037)
  activeId = id;
  // An opened conversation is a persisted one (an ephemeral chat never gets a sidebar row), so
  // incognito is off and locked here — it can only be chosen on a fresh chat (ADR 0034).
  setIncognito(false, false);
  // ...and it is persisted WITH history (an ephemeral chat never gets a sidebar row to open), so it is
  // shareable. Title from the same list the row action reads; the constant covers a not-yet-loaded list.
  setTopbarShare(id, conversations.find((c) => c.id === id)?.title ?? "This conversation");
  clearPendingAttachments();
  renderSidebar();
  clearThread();
  setThreadLoading(true);

  try {
    const [msgRes, modelRes, agentRes, toolsRes, turnRes] = await Promise.all([
      fetch(`/api/conversations/${encodeURIComponent(id)}/messages`),
      fetch(`/api/conversations/${encodeURIComponent(id)}/model`),
      fetch(`/api/conversations/${encodeURIComponent(id)}/agent`),
      fetch(`/api/conversations/${encodeURIComponent(id)}/tools`),
      // Is a turn running here (started on another device, or before an F5)? 204 when none, and a failure is just "no" (ADR 0153).
      fetch(`/api/chat/${encodeURIComponent(id)}/turn`).catch(() => null),
    ]);
    if (!msgRes.ok) return;
    const turns = await msgRes.json();
    renderTurns(id, turns);
    void cachePut("messages:" + id, turns); // mirror this history for offline viewing (ADR 0032)
    // The Artifacts button reads state, not history: a card can vanish with its tool messages (ADR 0084).
    void syncArtifactsButton(id);
    // Shared state (ADR 0089) is state too, not history: read it on every open.
    void loadSharedState(id);
    // Restore the model picker only after the history is on screen, so a failure
    // here can never prevent the conversation itself from rendering.
    if (modelRes.ok) setModel(await modelRes.json());
    // Restore this conversation's effective tool selection for the popover (ADR 0021). Hidden on an
    // agent chat, but harmless to hold the snapshot's set.
    if (toolsRes.ok) setChatTools(await toolsRes.json());
    // Then apply the agent binding — after the render + setModel, for the same reason.
    // The binding is already snapshotted server-side, so leave pendingAgentId null: a
    // resumed agent chat must never re-resolve (and rebind against) a deleted agent.
    const binding = agentRes.ok ? await agentRes.json() : null;
    if (binding) {
      activeAgentId = binding.agentId;
      activeAgentKind = binding.kind ?? null;
      pendingAgentId = null;
      setModel(binding.model);
      lockPicker(binding.name, binding.model);
    } else {
      activeAgentId = null;
      activeAgentKind = null;
      pendingAgentId = null;
      unlockPicker();
    }
    // Again, now the agent kind is known: a copilot chat offers no history actions (ADR 0092).
    syncMessageActions();
    // A turn still running: watch it (passively, ADR 0153 D13). Not awaited, so the spinner and the rest of the open are not held
    // for the length of a reply. completed/failed/interrupted need nothing: the history above already owns them.
    const turn = turnRes?.status === 200 ? await turnRes.json().catch(() => null) : null;
    if (turn?.status === "running" && id === activeId) {
      void attachToRunningTurn(id, turn.turnId, (finished) => repaintOpenConversation(id));
    } else if (turn?.status === "interrupted" && id === activeId) {
      // The server stopped under it (ADR 0175): offer to pick it up. The server refuses when the turn is already gone.
      renderContinueNotice(() => void send("Continue", { attachments: [], continueTurnId: turn.turnId }));
    }
  } catch {
    // Offline: render this chat's history from the cache if it was opened while online before.
    // The model/agent/tools siblings simply degrade — the composer can't send offline anyway.
    const cached = await cacheGet("messages:" + id);
    if (cached) renderTurns(id, cached);
  } finally {
    // A newer selectConversation owns the spinner now; only the latest open may hide it.
    if (id === activeId) setThreadLoading(false);
  }
}

// Re-reads and repaints the open conversation after a watched turn ended: its history now holds the whole turn.
async function repaintOpenConversation(id) {
  try {
    const res = await fetch(`/api/conversations/${encodeURIComponent(id)}/messages`);
    if (!res.ok || id !== activeId) return;
    const turns = await res.json();
    clearThread();
    renderTurns(id, turns);
    void cachePut("messages:" + id, turns);
    void syncArtifactsButton(id);
  } catch {
    // Offline: what is on screen stays.
  }
}

// Render a history array (from the network or the offline cache) into the open thread. Extracted
// so the live path and the offline-cache fallback in selectConversation share one renderer, and exported for the
// edit/regenerate/fork repaint (editfork.js, ADR 0092).
export function renderTurns(id, turns) {
  for (const turn of turns) {
    const msg = addMessage(turn.role === "user" ? "user" : "agent");
    if (turn.role === "user") {
      fillUserBubble(msg, turn.text, turn.attachments, id);
    } else {
      setAgentMarkdown(msg, turn.text);
      // History-restored reply: capture turn.text by closure so copy works after a reload too.
      addCopyButton(msg, turn.text);
      // An assistant turn may carry a generated image (ADR 0020); re-render it above the prose.
      for (const att of turn.attachments ?? []) addAgentImage(msg, id, att.id, att.fileName);
      // ...and the tool calls it made (ADR 0080), as the same folded section the live turn showed.
      // Order within this arm is irrelevant: the group self-positions above .prose.
      replayToolCalls(msg, turn.toolCalls);
      // ...and the artifacts it created or updated, as cards under the prose.
      renderArtifactCards(msg, id, turn.artifacts);
      // ...and the MCP App cards of its tool calls (ADR 0133), inert until the user activates them.
      renderMcpAppCards(msg, id, turn.toolCalls);
    }
  }
  syncMessageActions();
  scrollToBottom();
}

// `/?c={id}` (the office's "Open" link, ADR 0184). Waits for what a freshly loaded page fills in late (the list, the models, the
// default tools), so none of it overwrites the opened chat. Only an id in the user's own list opens: a link can never create a chat.
export async function openLinkedConversation(ready) {
  const params = new URLSearchParams(location.search);
  const id = params.get("c");
  if (!id) return;
  const bootId = activeId;
  params.delete("c");
  const rest = params.toString();
  history.replaceState(null, "", location.pathname + (rest ? "?" + rest : "") + location.hash);
  await ready;
  // Somebody who already moved on (opened another chat) wins over the link.
  if (activeId === bootId && conversations.some((c) => c.id === id)) await selectConversation(id);
}

export function startNewConversation() {
  closeDrawer();
  if (streaming) return;
  voice.stop(); // exit hands-free mode when switching chats (ADR 0037)
  activeId = crypto.randomUUID();
  activeAgentId = null;
  activeAgentKind = null;
  pendingAgentId = null;
  // A new regular chat starts from the user's default tool set (ADR 0021); null profile default = all.
  setChatTools(profile.enabledTools ?? allToolKeys());
  // ...and from their default model, so the picker doesn't inherit whatever the last-opened
  // conversation was pinned to. `defaultModel` is the server-RESOLVED default (/api/models).
  applyDefaultModel();
  clearPendingAttachments();
  unlockPicker();
  // A fresh chat is where incognito can be chosen — off by default, and interactive until first send.
  setIncognito(false, true);
  // ...and there is nothing in it to share yet. Clearing also drops the previous conversation as the
  // target, so Create can't mint a public link to a chat the user has just navigated away from.
  setTopbarShare(null);
  clearThread();
  setEmptyVisible(true);
  renderSidebar();
  input.focus();
}

export function wireConversations() {
  newChatBtn.addEventListener("click", startNewConversation);
}

export function setActiveId(value) {
  activeId = value;
}

export function setActiveAgentId(value) {
  activeAgentId = value;
}

export function setActiveAgentKind(value) {
  activeAgentKind = value;
}

export function setPendingAgentId(value) {
  pendingAgentId = value;
}
