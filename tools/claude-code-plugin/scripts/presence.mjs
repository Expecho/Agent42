// The hook command (ADR 0184). It never writes to stdout (Claude Code puts a SessionStart or UserPromptSubmit hook's stdout into the
// model's context) and always exits 0: the office being down must never touch a session.
import { buildReport, endpoint } from "./report.mjs";

async function main() {
  const env = process.env;
  const key = env.CLAUDE_PLUGIN_OPTION_API_KEY;
  const url = endpoint(env.CLAUDE_PLUGIN_OPTION_URL);
  if (!key || !url) return;

  let input = "";
  for await (const chunk of process.stdin) input += chunk;
  // The time the hook was started, not the time this line runs: hooks are async, and a slow start must not reorder two of them.
  const report = buildReport(JSON.parse(input), env, Math.round(performance.timeOrigin));
  if (!report) return;

  await fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-Api-Key": key },
    body: JSON.stringify(report),
    redirect: "error", // the key must never follow a redirect
    // SessionEnd hooks share a short budget.
    signal: AbortSignal.timeout(report.event === "session_end" ? 1000 : 2000),
  });
}

main().catch(() => {});
