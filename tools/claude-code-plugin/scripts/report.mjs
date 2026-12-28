// What leaves this machine (ADR 0184). A closed set, built field by field from a Claude Code hook payload: never the prompt, a tool's
// input or output, a path, the transcript or a message. Nothing here may copy the payload.
import { basename } from "node:path";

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

/** The project folder's name, reduced to the characters and length the office accepts, or undefined. */
export function repoName(projectDir) {
  const name = basename((projectDir || "").replaceAll("\\", "/"));
  const clean = name.replace(/[^\p{L}\p{N} _.-]/gu, "").replace(/ +/g, " ").trim().slice(0, 24).trim();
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
