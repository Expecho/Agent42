// What leaves this machine (ADR 0184). A closed set, built field by field from a Claude Code hook payload: never the prompt, a tool's
// input or output, a path, the transcript or a message. Nothing here may copy the payload.
import { basename, resolve } from "node:path";
import { homedir } from "node:os";

const EVENTS = {
  SessionStart: "session_start",
  SessionEnd: "session_end",
  UserPromptSubmit: "prompt",
  PreToolUse: "tool_start",
  PostToolUse: "tool_end",
  PostToolUseFailure: "tool_end",
  PermissionRequest: "waiting",
  Notification: "waiting",
  SubagentStart: "subagent_start",
  SubagentStop: "subagent_stop",
  Stop: "turn_end",
  StopFailure: "turn_failed",
  PreCompact: "compact",
};
const ASKING = new Set(["elicitation_dialog", "agent_needs_input"]);

/**
 * The project folder's name, reduced to the characters and length the office accepts, or undefined. The home folder is named after the
 * account, so it has none. Characters outside the basic plane are dropped: the server refuses them, and a cut could split one.
 */
export function repoName(projectDir, home = homedir()) {
  if (!projectDir || resolve(projectDir) === resolve(home)) return undefined;
  const name = basename((projectDir || "").replaceAll("\\", "/"));
  const clean = name.replace(/[\u{10000}-\u{10FFFF}]|[^\p{L}\p{N} _.-]/gu, "").replace(/ +/g, " ").trim().slice(0, 24).trim();
  return clean || undefined;
}

/** The report for one hook payload, or null when there is nothing to say. */
export function buildReport(hook, env, now = Date.now()) {
  const name = hook?.hook_event_name;
  const event = Object.hasOwn(EVENTS, name) ? EVENTS[name] : undefined;
  if (!event || typeof hook.session_id !== "string") return null;
  // A compaction restarts the session mid-turn: it is not a new, idle one.
  if (name === "SessionStart" && hook.source === "compact") return null;
  if (name === "Notification" && !ASKING.has(hook.notification_type)) return null;
  // A /compact typed at an idle prompt is followed by nothing, so it would read as "thinking" until the server gave up.
  if (name === "PreCompact" && hook.trigger === "manual") return null;

  const report = { event, session: hook.session_id, client: "claude-code", at: now };
  if (typeof hook.tool_name === "string") report.tool = hook.tool_name;
  if (typeof hook.agent_id === "string") report.subagent = hook.agent_id;
  if (event === "waiting") report.wait = name === "PermissionRequest" ? "permission" : "input";
  const repo = env.CLAUDE_PLUGIN_OPTION_SEND_REPO === "false" ? undefined : repoName(env.CLAUDE_PROJECT_DIR);
  if (repo) report.repo = repo;
  return report;
}

/** The presence route under the configured address, or null when it would send the key in the clear. */
export function endpoint(base) {
  let url;
  try {
    url = new URL(`${(base || "").replace(/\/+$/, "")}/api/canvas-mcp/presence`);
  } catch {
    return null;
  }
  const local = ["localhost", "127.0.0.1", "[::1]"].includes(url.hostname);
  return url.protocol === "https:" || (url.protocol === "http:" && local) ? url : null;
}
