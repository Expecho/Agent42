# Adding a tool server without writing any code

*Config-driven remote MCP servers: per-user, encrypted, hot-reloaded, and gated
per server.*

## Intro

The Model Context Protocol (MCP) is a standard interface between an AI agent and a tool
server. A server advertises its tools over a well-defined discovery call; a client asks
"what have you got?", gets back a list of names, descriptions and JSON schemas, and hands
those to a model as callable functions.

The interesting consequence is one most MCP write-ups skip past: **because every server
speaks the same protocol, integrating a new one doesn't have to be a code change.** If
your agent can already talk MCP, then "add the Dataverse server" and "add my company's
internal tools server" are the same operation — filling in a form — and neither of them
should require a deploy.

This post is about building that in [Agent42](../../README.md), my personal AI chat agent:
how a signed-in user adds their own remote MCP server from the web UI, and how its tools
show up in the next conversation with no restart, no per-server code, and no operator
involvement. It's the design recorded in
[ADR 0024](../../.agentic/decisions/0024-config-driven-remote-mcp-servers.md),
[0025](../../.agentic/decisions/0025-mcp-interactive-oauth-app-driven-pkce.md) and
[0026](../../.agentic/decisions/0026-per-mcp-server-selectable-tools.md).

The one-line version of why it works:

```csharp
McpClientTool : AIFunction : AITool
```

An MCP tool *is already* the type the agent's tool list holds. There is no adapter to
write. Everything below is about the plumbing around that fact — configuration, secrets,
auth, caching, and letting the user choose.

---

## The problem

Agent42 had accumulated tools the way most agent projects do: one at a time, each a
hand-written C# method registered with `AIFunctionFactory.Create`. Web search. Fetch a
page. Current location. Schedule a reminder. Each one is maybe forty lines and a
description string, and each one was a code change, a test, a PR, and a deploy.

That's fine for tools that are genuinely part of the product. It's a terrible model for
tools that are personal to one user. I wanted my agent to reach a Dataverse instance. That
is not a feature of Agent42 — it is a fact about *me*. Shipping it as application code
would mean:

- **A deploy per integration.** Every new tool server is a release.
- **Operator secrets for user resources.** A Dataverse client secret would live in
  GitHub Actions secrets and Container App config — the operator holding credentials to a
  user's system.
- **Dead weight for everyone else.** In a multi-user app, every user pays context-window
  cost for tool schemas they'll never call.
- **A growing surface I have to maintain.** Each integration is code with a lifecycle.

So the goal: **a user adds a server by filling in a form, and its tools work in their next
conversation.** No deploy, no operator, no code.

That goal drags four hard problems in with it.

**1. Secrets belong to users, not to the operator.** An MCP server usually needs
credentials. If a user types an API key into a form, that key must be encrypted at rest,
never echoed back, and never visible to me as the person who runs the app.

**2. Auth is not one thing.** A public server needs nothing. A commercial API wants a
static header. Dataverse wants an Entra ID service principal doing `client_credentials`.
And a server acting on a user's behalf needs *delegated* access — a real human completing
an interactive OAuth sign-in. These are four genuinely different mechanisms, with sharply
different risk profiles.

**3. Failure must be survivable.** Application code fails at deploy time, in CI, where you
see it. A user-configured remote server fails at *runtime* — the endpoint is wrong, the
host is down, the token expired. A dead MCP server must never take down the conversation,
the other tools, or grain activation.

**4. Everything about it is untrusted input.** An MCP server sees conversation content —
which in this app can include document excerpts, image URLs, and the user's street
address. And its tool *results* come back into the model's context, which makes every
server a prompt-injection channel. This isn't a reason not to build it; it's a reason the
user's consent has to be explicit and granular.

---

## The solution

### Shape: a per-user config overlay

The pattern was already in the codebase. Agent42 does the same trick for model providers
([ADR 0018](../../.agentic/decisions/0018-user-configurable-model-providers.md)): a
per-user overlay grain holding config, with encrypted secrets and a version number. MCP
servers are that pattern applied to tools instead of models.

A user's servers live in an Orleans grain keyed by user id, riding the existing
`agent-state` storage provider on a new `mcp-servers` state — **no new Cosmos container**:

```csharp
[GenerateSerializer]
[Alias("Agent42.Agents.StoredMcpServer")]
public sealed record StoredMcpServer(
    [property: Id(0)] string Id,
    [property: Id(1)] string Name,
    [property: Id(2)] string Endpoint,
    [property: Id(3)] string Auth,
    [property: Id(4)] bool Enabled,
    // ── Header mode ─────────────────────────────────────────────────
    [property: Id(5)] string? HeaderName = null,
    [property: Id(6)] string? HeaderValueCiphertext = null,
    // ── ClientCredentials mode (MSAL) — Phase 2 ─────────────────────
    [property: Id(7)] string? Authority = null,
    [property: Id(8)] string? ClientId = null,
    [property: Id(9)] string? ClientSecretCiphertext = null,
    [property: Id(10)] IReadOnlyList<string>? Scopes = null,
    // ── InteractiveOAuth mode — Phase 3 ─────────────────────────────
    [property: Id(11)] string? TokenCiphertext = null);
```

Two deliberate details. `Auth` is a **string**, not the enum — so an overlay persisted
before a future auth mode existed still deserializes. And every field from `Authority`
onward has a default, so a Phase-1 record reads back with the Phase-2/3 fields null. The
three phases shipped as three separate PRs against this one type with no migration between
them.

Note also what the field names say out loud: `HeaderValueCiphertext`,
`ClientSecretCiphertext`, `TokenCiphertext`. The grain never holds plaintext. Encryption
happens in the API layer, before the grain sees the value, via a dedicated
`IMcpSecretProtector` with its own Data Protection purpose (`Agent42.Mcp.Secret.v1`) so
MCP secrets can be rotated independently of provider secrets. On read they're masked to a
boolean `hasHeaderValue`; on update, blank means *keep the stored one*. A secret goes in
and never comes back out.

### Flow: from a form to a tool call

```mermaid
graph TD
    U[User: Preferences →<br/>MCP servers] -->|POST /api/mcp-servers| API[Minimal API]
    API -->|encrypt secrets<br/>IMcpSecretProtector| CFG[UserMcpConfigGrain<br/>version++]
    CFG --> COS[(Cosmos<br/>mcp-servers state)]

    AG[AgentGrain<br/>OnActivateAsync] -->|GetForUserAsync userId| TP[UserMcpToolProvider<br/>singleton]
    TP -->|cache miss on version| CFG
    TP -->|connect, 10s timeout| S1[MCP server A]
    TP -->|connect, 10s timeout| S2[MCP server B]
    TP -->|McpServerTools per server| AG
    AG -->|BuildAgent: gate per server| L[List of AITool]
    L --> M[Model]
```

A singleton `IUserMcpToolProvider` sits between the config and the agent. It connects to
the user's enabled servers, caches the result against the overlay's **version number**, and
hands back tools grouped per server. Because the cache key is the version, a save
invalidates it automatically — which is the whole no-restart story. The user's change
takes effect on the next activation of each of their conversation grains.

```csharp
public async Task<McpToolSet> GetForUserAsync(string userId, CancellationToken cancellationToken = default)
{
    var version = await _grains.GetGrain<IUserMcpConfigGrain>(userId).GetVersionAsync();
    var cache = _caches.GetOrAdd(userId, _ => new UserCache());

    // Serialize resolution per user so two concurrent activations don't both open connection storms;
    // a cache hit on the current version returns without connecting.
    await cache.Gate.WaitAsync(cancellationToken);
    try
    {
        if (cache.TryGet(version, out var hit))
        {
            return hit;
        }

        var config = await _grains.GetGrain<IUserMcpConfigGrain>(userId).GetAsync();
        var (servers, connections) = await ConnectAllAsync(userId, config, cancellationToken);
        var set = new McpToolSet(servers, version);

        cache.Store(version, set, connections);
        await cache.EvictBeyondAsync(RetainedVersionsPerUser, _logger);
        return set;
    }
    finally
    {
        cache.Gate.Release();
    }
}
```

The version check is a cheap grain call; the expensive part only runs on a miss. The
per-user semaphore matters more than it looks — opening three conversations at once would
otherwise have three activations each independently dialling every configured server.

The grain resolves it once, on activation, before it builds the agent:

```csharp
// src/Agent42.Agents/AgentGrain.cs:152
_mcpServers = (await _mcpToolProvider.GetForUserAsync(_userId, cancellationToken)).Servers;
```

That ordering is load-bearing and not obvious. `BuildAgent` is synchronous, and the
reminder path reuses the same `_agent` object for the life of the activation — so
resolving MCP tools *after* the build would silently omit them from the first chat turn
**and every scheduled turn on that activation**. It's the third field on this grain with
that exact hazard, and it has a test named after it.

### Failure: best-effort, always

Connecting to a stranger's HTTP endpoint during grain activation is a liability. So every
connection gets a timeout and a `try`:

```csharp
using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
timeout.CancelAfter(ConnectTimeout);   // 10 seconds
try
{
    var connection = await _connectionFactory.ConnectAsync(server, secrets, timeout.Token);
    // Wrap each tool so its persisted result is bounded (ADR 0004), preserving name + schema.
    servers.Add(new McpServerTools(server.Id, [.. connection.Tools.Select(WrapForTruncation)]));
    connections.Add(connection.Connection);
}
catch (Exception ex)
{
    // Best-effort: a dead/slow/misconfigured server is skipped, never fatal to activation or the
    // rest of the tool set (the overlay best-effort rule, ADR 0018). Still recorded as an empty
    // group so its id survives for wildcard expansion.
    _logger.LogWarning(ex,
        "MCP server {Server} for user {User} could not be reached; skipping its tools.",
        server.Name, userId);
    servers.Add(new McpServerTools(server.Id, []));
}
```

A broken server costs you that server's tools and nothing else. Note the `catch` still
appends an **empty group** rather than dropping the server — the id is needed downstream,
which I'll come back to.

**The cache needed a bound, and this one nearly slipped through.** The model-provider
overlay this design copies caches forever, which is fine because a chat-client factory is a
cheap object. An `McpClient` is a *live socket*. Copying the unbounded cache would have
leaked one open connection per config edit. So the MCP provider retains the two most recent
versions per user and disposes the rest:

```csharp
private const int RetainedVersionsPerUser = 2;
private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
```

Same shape, different resource lifecycle. Worth checking whenever you copy a caching
strategy across.

### The 2 MB trap

Agent42 persists each conversation as a single Cosmos item, hard-capped at 2 MB — and a
tool's *return value* is part of that history forever. A remote server's response size is
entirely outside my control, so every MCP tool is wrapped in a truncating decorator:

```csharp
/// <summary>
/// The budget an MCP tool's <b>return value</b> must fit in (mirrors <see cref="WebToolLimits"/>).
/// … a remote MCP server's result is attacker-uncontrolled in size, so an unbudgeted result
/// would sit in history forever, be re-sent every turn, and eventually make WriteStateAsync
/// fail *after* the model already answered — bricking the conversation, in production only.
/// </summary>
public static class McpToolLimits
{
    public const int MaxToolResultLength = 8 * 1024;
    public const string TruncationMarker = "\n\n[truncated]";
}
```

The wrapper is a `DelegatingAIFunction`, which forwards name, description and JSON schema
unchanged — so the model's view of the tool is identical, and only the return value is
bounded:

```csharp
internal sealed class TruncatingMcpTool(AIFunction inner) : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var raw = await base.InvokeCoreAsync(arguments, cancellationToken);

        // MCP results surface as a JsonElement; ToString() yields its compact JSON. Under budget,
        // return the raw value so structure is preserved; over budget, return a truncated string.
        var text = raw as string ?? raw?.ToString() ?? "";
        return text.Length <= McpToolLimits.MaxToolResultLength
            ? raw
            : text[..McpToolLimits.MaxToolResultLength] + McpToolLimits.TruncationMarker;
    }
}
```

Under budget it returns the *raw* object so structure is preserved; only an oversized
result degrades to a truncated string. The failure it prevents is nasty: the write fails
*after* the model has answered, so the user sees a reply and then a permanently broken
conversation, in production only (test stores have no 2 MB limit).

### Auth, staged by risk

Four modes, shipped in three phases, deliberately in increasing order of risk:

| Mode | Mechanism | Phase |
|---|---|---|
| `None` | Nothing | 1 |
| `Header` | Static header via the transport's `AdditionalHeaders` | 1 |
| `ClientCredentials` | MSAL service-principal token, dynamic, via an `AuthHeaderHandler` | 2 |
| `InteractiveOAuth` | Authorization code + PKCE, human sign-in | 3 |

All four collapse into one connection factory, which is where the "no per-server code"
claim actually cashes out — every server in the world goes through this method:

```csharp
Enum.TryParse<McpAuthMode>(server.Auth, ignoreCase: true, out var mode);

// Header mode: stamp the static header via AdditionalHeaders. None mode adds nothing.
if (mode == McpAuthMode.Header && !string.IsNullOrEmpty(secrets.HeaderValue))
{
    options.AdditionalHeaders = new Dictionary<string, string> { [server.HeaderName!] = secrets.HeaderValue };
}

// InteractiveOAuth mode: the provider already refreshed the access token at connect time (app-owned
// refresh), so it is a static Bearer for this connection's life — stamp it via AdditionalHeaders, no
// per-request handler. A mid-life expiry is picked up on the next activation (accepted staleness).
if (mode == McpAuthMode.InteractiveOAuth && !string.IsNullOrEmpty(secrets.OAuthAccessToken))
{
    options.AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {secrets.OAuthAccessToken}" };
}

// ClientCredentials mode: a dynamic MSAL token stamped per request by AuthHeaderHandler over a plain
// HttpClient the transport owns. The plain client is never DI-resolved, so no resilience inheritance.
var transport = mode == McpAuthMode.ClientCredentials
    ? new HttpClientTransport(options, new HttpClient(new AuthHeaderHandler(new ClientCredentialsTokenProvider(
        server.Authority!, server.ClientId!, secrets.ClientSecret!, [.. server.Scopes ?? []]))
        { InnerHandler = new SocketsHttpHandler() }), _loggerFactory, ownsHttpClient: true)
    : new HttpClientTransport(options, _loggerFactory);

var client = await McpClient.CreateAsync(transport, loggerFactory: _loggerFactory, cancellationToken: cancellationToken);
var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
IReadOnlyList<AITool> raw = [.. tools.Cast<AITool>()];
```

That last line is the payoff of the whole design. `tools.Cast<AITool>()` — a plain cast.
No adapter, no schema translation, no per-server mapping.

Two of the three authenticated modes deliberately use
`HttpClientTransportOptions.AdditionalHeaders` rather than a `DelegatingHandler`: with no
DI-resolved `HttpClient` in the picture, they can't accidentally inherit the service
defaults' retry pipeline. (A named `HttpClient` silently inheriting retries is a separate
trap in this codebase.) Only `ClientCredentials` has genuinely per-request tokens, so it's
the one mode that needs the handler — over a plain `HttpClient`, for the same reason.

**Phase 3 is the one with a real design decision in it.** The `ModelContextProtocol` SDK
ships an OAuth flow, and Agent42 doesn't use it. The SDK drives authorization through a
delegate:

```csharp
AuthorizationRedirectDelegate(authorizationUri, redirectUri, ct) → Task<string>
```

That signature encodes a desktop assumption: open a browser, **block**, and return the
code when it arrives. A web app can't honour it. The flow here is two independent HTTP
requests — `GET /api/mcp/oauth/start` and, some seconds later after an external identity
provider redirects the browser, `GET /api/mcp/oauth/callback` — with no call stack
spanning them. There's nothing to block.

So the app drives authorization-code + PKCE itself. `/start` does RFC 9728 protected-
resource-metadata discovery, optionally registers a client dynamically (RFC 7591),
generates the PKCE verifier and `state`, stashes them in a pending grain, and 302s to the
authorization endpoint:

```csharp
app.MapGet("/api/mcp/oauth/start", async (string serverId, McpOAuthClient oauth, IGrainFactory grains, HttpContext http) =>
{
    var userId = http.GetUserId();
    var overlay = await grains.GetGrain<IUserMcpConfigGrain>(userId).GetAsync();
    var server = overlay.Servers.FirstOrDefault(s => string.Equals(s.Id, serverId, StringComparison.OrdinalIgnoreCase));
    if (server is null
        || !Enum.TryParse<McpAuthMode>(server.Auth, ignoreCase: true, out var mode)
        || mode != McpAuthMode.InteractiveOAuth)
    {
        return Results.Text("No InteractiveOAuth MCP server with that id.", "text/plain", statusCode: StatusCodes.Status404NotFound);
    }

    var mcpEndpoint = new Uri(server.Endpoint);
    var redirectUri = new Uri($"{http.Request.Scheme}://{http.Request.Host}/api/mcp/oauth/callback");
    var config = await oauth.DiscoverAsync(mcpEndpoint, http.RequestAborted);
    // … PKCE + state → pending grain → 302 to the authorization endpoint
});
```

`/callback` validates `state` via a one-time `TakeAsync`, exchanges the code, and persists
the access + refresh tokens encrypted into `TokenCiphertext` — one JSON bundle carrying
token, refresh token, token endpoint, client id and scopes, so Phase 3 needed **no new
schema field**.

**Both endpoints stay behind Easy Auth.** Agent42 has an authentication carve-out
mechanism (`excludedPaths`) used elsewhere for machine-to-machine calls, and using it here
would be catastrophic in a quiet way: `GetUserId()` would return `local-dev` and the
tokens would bind to the wrong user. It works precisely *because* the external provider
redirects the **browser**, which re-enters through the existing session cookie.

Refresh happens at connect time, not per request — the tool provider decrypts the bundle
and refreshes if it's near expiry. That keeps the connection factory free of grain
dependencies, at the cost of one extra reconnect on the next activation (persisting a
refreshed token bumps the overlay version, invalidating the cache).

One honest caveat, written into the ADR: **the outbound targets are response-controlled.**
The MCP endpoint is the user's own config, but the authorization, token and registration
URLs are *discovered from that server's responses* — a compromised server could aim the
token POST at another host. That's accepted under the same rationale as a user-configured
model endpoint (you configured it, you trust it), and the callback never reflects an
upstream error body back into the browser.

### Letting the user choose which servers

Agent42 already had a three-layer tool picker — a user default, a per-conversation
override, and a per-agent set — built on a catalog of static keys with a `null == all`
sentinel.

MCP breaks that model in an interesting way: **MCP tool names are user-defined and
dynamic**, so they can't be in a static catalog. And the catalog's filter keeps unmapped
names *unconditionally*, which means MCP tools would have bypassed the picker entirely.
So they're gated per **server**, not per tool name, in a block sitting deliberately between
the per-tool filter and the capability intersection:

```csharp
if (capabilities.SupportsTools)
{
    foreach (var server in _mcpServers)
    {
        if (ToolCatalog.IsMcpServerEnabled(server.ServerId, enabled))
        {
            tools.AddRange(server.Tools);
        }
    }
}
```

The first cut (ADR 0024) had one `mcp` checkbox turning every server on or off together.
Users wanted per-server choice, which raised a migration question: stored selections
already contained the literal string `"mcp"`, and reinterpreting persisted state is exactly
how you break people.

The fix was to **repurpose the old key as a wildcard** rather than migrate:

```csharp
public const string Mcp = "mcp";
public const string McpServerKeyPrefix = "mcp:";

public static string McpServerKey(string serverId) => McpServerKeyPrefix + serverId;

public static bool IsMcpServerEnabled(string serverId, ISet<string> enabled)
    => enabled.Contains(Mcp) || enabled.Contains(McpServerKey(serverId));
```

`mcp` stays in the "all selectable keys" list — so `null == all` and every legacy selection
keep enabling every server — but it's removed from the rendered descriptors, so it's no
longer a checkbox. Zero migration; every existing selection means what it always meant.

That leaves one genuinely sharp edge, and it's the kind of bug that ships quietly. The
effective-tools endpoint returns the wildcard for a null selection. The picker renders
only keys it has checkboxes for. `mcp` no longer has one. So a user opening the picker and
pressing Save without touching anything would drop the wildcard, add no per-server key, and
**silently disable every MCP server**. The fix is to expand the wildcard into concrete
`mcp:{serverId}` keys before the picker ever sees it:

```csharp
// src/Agent42.Agents/AgentGrain.cs:498
=> Task.FromResult(ExpandMcpWildcard(EffectiveEnabledTools()));
```

— which is why the connect-failure path above still records an **empty group** for an
unreachable server. If a skipped server vanished from that list, its id would be missing
from the expansion, and a no-op Save would disable a server that happened to be down at the
moment you opened the dialog. A `catch` block quietly holding up a UI invariant three
layers away is the sort of coupling worth a comment, and it has one.

---

## What it cost, and what it bought

The bought part is straightforward: adding a tool server is now a form, not a release.
Three auth mechanisms including full interactive OAuth, and still zero lines of
server-specific code. The MCP bet — one protocol, one integration — held up.

The cost is that a whole class of failure moved from build time to runtime. Application
code that doesn't compile never ships; a user-configured endpoint fails at 3am on a host I
don't control. Most of the work above is really about that shift: timeouts, best-effort
skips, bounded caches over live sockets, truncated results, encrypted-at-rest secrets that
never round-trip.

And the security posture genuinely widened. An MCP server sees conversation content, and
its results re-enter the model's context — a prompt-injection channel reachable from a
server a user added themselves. The mitigations are consent-shaped rather than technical:
the surface opens only when a user deliberately adds a server *and* enables it in the
picker, and per-server selection means "use this one here, not there" is expressible.

If I were giving one piece of advice to someone building this: **the protocol integration
is the easy part.** `McpClientTool` is already an `AITool`; that bit is an afternoon. The
work is everything around it — config lifecycle, secret handling, auth staging, failure
containment, and letting the user say no. Budget accordingly.
