import { test } from "node:test";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createServer } from "node:http";
import { fileURLToPath } from "node:url";
import { buildReport, endpoint, repoName } from "./report.mjs";

const script = fileURLToPath(new URL("./presence.mjs", import.meta.url));
const CANARY = "CANARY-SECRET";
const ALLOWED = ["event", "session", "client", "at", "tool", "subagent", "wait", "repo"];

const payload = (hook_event_name, extra = {}) => ({
  hook_event_name,
  session_id: "0123456789abcdef",
  cwd: `/home/${CANARY}`,
  transcript_path: `/home/${CANARY}/t.jsonl`,
  prompt: CANARY,
  tool_input: { command: CANARY },
  tool_response: { stdout: CANARY },
  message: CANARY,
  last_assistant_message: CANARY,
  permission_suggestions: [CANARY],
  ...extra,
});

test("only the allowed fields leave, whatever the payload holds", () => {
  const report = buildReport(payload("PermissionRequest", { tool_name: "Bash", agent_id: "a1" }), { CLAUDE_PROJECT_DIR: "C:\\src\\my-repo" }, 5);

  assert.deepEqual(report, { event: "waiting", session: "0123456789abcdef", client: "claude-code", at: 5, tool: "Bash", subagent: "a1", wait: "permission", repo: "my-repo" });
  assert.ok(!JSON.stringify(report).includes("CANARY"));
  assert.ok(Object.keys(report).every((k) => ALLOWED.includes(k)));
});

test("each hook maps to its event, and the ones with nothing to say send nothing", () => {
  const event = (name, extra) => buildReport(payload(name, extra), {})?.event;

  assert.equal(event("SessionStart", { source: "startup" }), "session_start");
  assert.equal(event("SessionStart", { source: "compact" }), undefined);
  assert.equal(event("PostToolUseFailure"), "tool_end");
  assert.equal(event("PreCompact", { trigger: "auto" }), "compact");
  assert.equal(event("PreCompact", { trigger: "manual" }), undefined);
  assert.equal(event("Notification", { notification_type: "agent_needs_input" }), "waiting");
  assert.equal(event("Notification", { notification_type: "idle_prompt" }), undefined);
  assert.equal(event("StopFailure"), "turn_failed");
  assert.equal(event("Unknown"), undefined);
  assert.equal(event("toString"), undefined);
});

test("the repo name is cleaned, cut, and can be turned off", () => {
  assert.equal(repoName("/x/My (cool) repo"), "My cool repo");
  assert.equal(repoName(`/x/${"a".repeat(40)}`), "a".repeat(24));
  assert.equal(repoName(""), undefined);
  assert.equal(repoName("/home/peter", "/home/peter"), undefined);
  assert.equal(repoName("/x/app\u{1D400}name"), "appname");
  const off = buildReport(payload("Stop"), { CLAUDE_PROJECT_DIR: "/x/secret", CLAUDE_PLUGIN_OPTION_SEND_REPO: "false" });
  assert.equal(off.repo, undefined);
});

test("the key is only sent over https, or to this machine", () => {
  assert.equal(endpoint("https://chat.example.com/").href, "https://chat.example.com/api/canvas-mcp/presence");
  assert.ok(endpoint("http://localhost:61326"));
  assert.equal(endpoint("http://chat.example.com"), null);
  assert.equal(endpoint("not a url"), null);
  assert.equal(endpoint(undefined), null);
});

function run(env, input) {
  return new Promise((resolve) => {
    const child = spawn(process.execPath, [script], { env: { ...process.env, ...env } });
    let out = "";
    child.stdout.on("data", (d) => (out += d));
    child.stderr.on("data", (d) => (out += d));
    child.on("close", (code) => resolve({ code, out }));
    child.stdin.end(input);
  });
}

const config = (url) => ({ CLAUDE_PLUGIN_OPTION_URL: url, CLAUDE_PLUGIN_OPTION_API_KEY: "sk_canvas_test" });

async function serve(handler) {
  const server = createServer(handler);
  await new Promise((r) => server.listen(0, "127.0.0.1", r));
  return { url: `http://127.0.0.1:${server.address().port}`, close: () => server.close() };
}

test("it posts the report with the key, silently", async () => {
  const seen = [];
  const server = await serve((req, res) => {
    let body = "";
    req.on("data", (d) => (body += d));
    req.on("end", () => {
      seen.push({ url: req.url, key: req.headers["x-api-key"], body: JSON.parse(body) });
      res.writeHead(204).end();
    });
  });

  const result = await run(config(server.url), JSON.stringify(payload("UserPromptSubmit")));
  server.close();

  assert.deepEqual(result, { code: 0, out: "" });
  assert.equal(seen[0].url, "/api/canvas-mcp/presence");
  assert.equal(seen[0].key, "sk_canvas_test");
  assert.equal(seen[0].body.event, "prompt");
  assert.ok(!JSON.stringify(seen[0].body).includes("CANARY"));
});

test("it never follows a redirect", async () => {
  let followed = 0;
  const server = await serve((req, res) => {
    if (req.url === "/elsewhere") followed++;
    res.writeHead(307, { Location: "/elsewhere" }).end();
  });

  const result = await run(config(server.url), JSON.stringify(payload("Stop")));
  server.close();

  assert.deepEqual(result, { code: 0, out: "" });
  assert.equal(followed, 0);
});

test("a server that is down, bad input, or no configuration is silent", async () => {
  const down = config("http://127.0.0.1:1");

  assert.deepEqual(await run(down, JSON.stringify(payload("Stop"))), { code: 0, out: "" });
  assert.deepEqual(await run(down, "not json"), { code: 0, out: "" });
  assert.deepEqual(await run({ CLAUDE_PLUGIN_OPTION_URL: "", CLAUDE_PLUGIN_OPTION_API_KEY: "" }, "{}"), { code: 0, out: "" });
});
