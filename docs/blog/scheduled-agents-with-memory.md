# Agents that remember, and agents that wake up

*Building scheduled prompts and durable conversation memory with the Microsoft Agent
Framework and Orleans.*

Most "AI agent" demos are stateless request/response: you type, a model answers, the
process forgets. That is fine for a chatbot. It falls apart the moment you want an agent
that remembers last Tuesday's conversation, or one that does something *on its own* at
07:00 tomorrow morning.

This post is about the two ingredients that fix that, and how they fit together in
Agent42, a personal AI chat agent I run on Azure Container Apps.

---

## The two frameworks

### Microsoft Agent Framework

The Microsoft Agent Framework is Microsoft's library for building agents on top of a chat
model. Its job is the loop *around* the model call: system instructions (the persona),
tool/function calling, retrieval providers that inject context before each turn, and
streaming.

Two of its concepts matter here:

- **`ChatClientAgent`** — an agent bound to an `IChatClient` (Azure OpenAI, OpenAI,
  Ollama, anything OpenAI-compatible), a set of instructions, and a list of `AITool`s.
- **`AgentSession`** — the conversation. Crucially, it is *serializable*: you can
  `SerializeSessionAsync` it to JSON, put that JSON anywhere, and
  `DeserializeSessionAsync` it back later.

That second point is the whole reason this architecture works. The framework does not
insist on owning your conversation state. Hand it a blob, get a conversation back.

> Note: in Agent Framework 1.13 this type is `AgentSession` with async
> serialize/deserialize. Older samples call it `AgentThread` with sync methods — the
> rename will bite you if you copy from a blog post written six months ago.

### Orleans

[Orleans](https://learn.microsoft.com/dotnet/orleans/) is a .NET implementation of the
**virtual actor** model. You define a *grain*: a small, single-threaded object with a
stable string or GUID identity.

The parts that make it interesting for agents:

| Feature | What it buys you |
|---|---|
| **Virtual actors** | A grain always "exists". You call `GetGrain<T>("some-id")` and the runtime activates it on some server, or routes to it if it's already live. No lifecycle management. |
| **Single-writer** | Exactly one activation of a given grain id exists cluster-wide, and it processes one call at a time. No locks. |
| **Persistent state** | `IPersistentState<T>` reads on activation and writes on demand, to a pluggable store (Cosmos DB here). |
| **Durable reminders** | A grain can register a named, persisted timer. It survives deactivation, silo restart, and redeployment — the runtime finds the grain and wakes it up. |

Orleans has been running Halo's backend for over a decade. It is not a toy.

---

## The use case

I wanted two things out of my chat agent that a stateless API can't give you:

**1. Conversation memory.** Not "memory" in the vector-database sense — just the boring,
essential kind. I close the tab, come back three days later, open the conversation, and
it's all still there: what I asked, what the model answered, which images I attached,
which documents it retrieved from. The agent picks up mid-thought.

**2. Scheduled prompts.** I want to say, in plain language:

> "Remind me to stand up every 30 minutes."
> "Check in on me every morning and ask what I'm working on."
> "Summarize this conversation in an hour."

…and have the agent actually do it. Not a notification — an *agent turn*. The scheduled
instruction is sent to the model as a user message, the model responds, and that
exchange lands in the conversation history. When I come back, there's a message waiting
that the agent wrote while I was away.

Those two requirements are more entangled than they look. A scheduled prompt is
worthless without memory — it has to fire *into* the conversation it was created in, with
the persona and history intact. And memory is what makes the fired turn readable later.

---

## Why actors + Agent Framework is the right shape

Take the naive version: a stateless web API, a `conversations` table, and a background
job system (Hangfire, Quartz, Azure Functions timers) for the schedules. It works, but
you inherit three problems:

**Concurrency.** Two browser tabs, or a scheduled job firing while the user is typing,
both mutate the same conversation. Now you need optimistic concurrency, retries, and a
merge story for a conversation history that is fundamentally append-ordered. You will get
this wrong at least once.

**Locality.** Every turn means: load history from the database, deserialize, call the
model, reserialize, save. For a warm conversation that's pure overhead.

**Two homes for one thing.** The schedule lives in the job system; the conversation lives
in the database; the job needs to reach into the conversation to do anything useful. Two
stores, two lifecycles, and an orphan problem when a conversation is deleted.

The actor model collapses all three:

- A grain is **single-writer by construction**. Concurrency problem: gone. Not mitigated —
  structurally absent.
- A grain is **stateful in memory** between calls. The deserialized `AgentSession` stays
  live on a warm activation. Locality problem: gone.
- A grain **owns its reminders**. The schedule and the conversation are the same object,
  addressed by the same id, persisted in the same state item. There is no orphan case,
  because there is no second home.

And the Agent Framework fits because its session is *just a serializable value*. It has no
opinion about where that value lives, which means it can live in grain state. If the
framework insisted on server-side threads (as hosted-agent services do), none of this
would work — you couldn't bind a local Orleans reminder to a conversation that lives in
someone else's service.

**The one-sentence version:** the Agent Framework owns the turn, Orleans owns the
conversation's identity, lifetime, and clock.

---

## How Agent42 does it

### One grain per conversation

The core decision (recorded as [ADR 0001](../../.agentic/decisions/0001-orleans-grain-per-conversation-agent.md)):
one `AgentGrain` per `(user, conversation)`, wrapping one `ChatClientAgent`.

```csharp
public sealed partial class AgentGrain : Grain, IAgentGrain, IRemindable
{
    public const string StorageProviderName = "agent-state";

    private readonly IPersistentState<AgentGrainState> _state;
    private AIAgent _agent = null!;
    private AgentSession _session = null!;

    public AgentGrain(
        [PersistentState("agent", StorageProviderName)] IPersistentState<AgentGrainState> state,
        IUserChatClientFactoryProvider chatClientFactoryProvider,
        /* … */)
    { … }
}
```

Note what the constructor asks for: state, and a way to get a chat client. The grain does
not ask for a scheduler, a repository, or a conversation service. It *is* those things.

The grain key is `{userId}/{conversationId}` — built in exactly one place:

```csharp
// src/Agent42.Backend/AgentApi.cs:795
private static string AgentKey(string userId, string conversationId)
    => $"{userId}/{conversationId}";
```

That's a nice security property that falls out of the design for free: the userId comes
from the authenticated identity, never the request body, so one user cannot address
another user's conversation. There is no lookup to get wrong.

```mermaid
graph LR
    B[Browser] -->|POST /api/chat/:id| API[Minimal API]
    API -->|GetGrain&lt;IAgentGrain&gt;<br/>userId/conversationId| G[AgentGrain]
    G --> AF[ChatClientAgent<br/>Agent Framework]
    AF --> M[Azure OpenAI / any<br/>OpenAI-compatible model]
    G <-->|IPersistentState| C[(Cosmos DB<br/>agent-state)]
    R[Orleans Reminder<br/>Service] -.->|ReceiveReminder| G
    R <--> C
```

### Memory: the session is grain state

The persisted state is deliberately small. The conversation itself is one string:

```csharp
// src/Agent42.Agents/AgentGrainState.cs
[GenerateSerializer]
[Alias("Agent42.Agents.AgentGrainState")]
public sealed class AgentGrainState
{
    [Id(0)]
    public string? SerializedSession { get; set; }

    /// <summary>
    /// Reminders scheduled for this conversation, keyed by reminder name. Kept in sync
    /// with the Orleans reminders registered by the grain.
    /// </summary>
    [Id(1)]
    public Dictionary<string, ReminderInfo> ScheduledPrompts { get; set; } = [];

    // … model id, agent persona snapshot, attachment refs, document names …
}
```

Restoring a conversation is the entire content of `OnActivateAsync` — deserialize, or
start fresh:

```csharp
// src/Agent42.Agents/AgentGrain.cs:156
_session = _state.State.SerializedSession is { Length: > 0 } serialized
    ? await _agent.DeserializeSessionAsync(
        JsonSerializer.Deserialize<JsonElement>(serialized), cancellationToken: cancellationToken)
    : await _agent.CreateSessionAsync(cancellationToken);
```

That's it. That's the memory feature. Orleans decides *when* to activate and deactivate;
the grain only has to answer "what was I saying?" when it wakes up.

The write side is the mirror image, at the end of every turn:

```csharp
// src/Agent42.Agents/AgentGrain.cs — end of ChatCoreAsync
var serializedSession = await _agent.SerializeSessionAsync(_session);
_state.State.SerializedSession = JsonSerializer.Serialize(serializedSession);
await _state.WriteStateAsync();
```

And the store it lands in is one registration at startup:

```csharp
// src/Agent42.Backend/Program.cs
silo.AddCosmosGrainStorage(AgentGrain.StorageProviderName, options =>
{
    options.ConfigureCosmosClient(sp =>
        ValueTask.FromResult(sp.GetRequiredService<CosmosClient>()));
    options.DatabaseName = "agent42";
    options.ContainerName = "agent-state";
    options.IsResourceCreationEnabled = false;
});
```

Swap that block for one line and the whole thing runs offline with no Azure account —
which is literally what the local dev host does:

```csharp
// tools/Agent42.DevHost/Program.cs:109
silo.AddMemoryGrainStorage(AgentGrain.StorageProviderName);
```

Note the `[Id(n)]` attributes — Orleans serializes by field id, so appending a new
property with a trailing id is a non-breaking change against state already in Cosmos.
Several features in this repo shipped with zero migration precisely because they only
appended.

### Scheduling: a tool that registers a reminder

The model schedules things by calling a tool. `schedule_prompt` is a plain private method
on the grain, registered as an `AIFunction`:

```csharp
// src/Agent42.Agents/AgentGrain.cs:1124
private async Task<string> SchedulePromptAsync(
    [Description("A short, stable identifier for the reminder, e.g. 'stand-up'. Reusing a name updates the existing reminder.")] string name,
    [Description("The prompt that is sent to the agent when the reminder fires, e.g. 'Remind the user to stand up and stretch.'")] string prompt,
    [Description("Minutes from now until the reminder first fires. Must be at least 1.")] double dueInMinutes,
    [Description("Minutes between repeats after the first firing. Must be at least 1.")] double repeatEveryMinutes)
{
    if (dueInMinutes < 1 || repeatEveryMinutes < 1)
    {
        return "Orleans reminders fire at most once per minute, so both the initial " +
            "delay and the repeat interval must be at least 1 minute.";
    }

    await this.RegisterOrUpdateReminder(
        name,
        TimeSpan.FromMinutes(dueInMinutes),
        TimeSpan.FromMinutes(repeatEveryMinutes));

    _state.State.ScheduledPrompts[name] = new ReminderInfo(
        name, prompt, dueInMinutes, repeatEveryMinutes, DateTimeOffset.UtcNow, TimesFired: 0);
    await _state.WriteStateAsync();

    return $"Reminder '{name}' scheduled: first firing in {dueInMinutes} minute(s), " +
        $"repeating every {repeatEveryMinutes} minute(s).";
}
```

Two details worth pulling out.

**The tool binds to `this`.** `this.RegisterOrUpdateReminder(...)` is the grain
registering its *own* reminder. The tool doesn't call a scheduling service and pass a
conversation id along — it has no id to get wrong. This is the payoff for hosting the
agent *inside* the actor rather than beside it.

**The reminder is registered *and* described.** Orleans reminders carry a name and a
schedule but no payload, so the grain persists a `ReminderInfo` next to the session
holding the actual prompt text. Reminder name is the join key, and it's also the
idempotency key — reusing a name *updates* rather than duplicating, which is exactly the
semantics you want when a user says "actually make that every 20 minutes."

**Validation returns prose, not exceptions.** The `< 1` guard returns a sentence *to the
model*, which relays it to the user and asks how to adjust. Tool failures in an agent
system are usually best modelled as conversation, not as faults.

### The firing path

```csharp
// src/Agent42.Agents/AgentGrain.cs:1480
public async Task ReceiveReminder(string reminderName, TickStatus status)
{
    // A scheduled prompt never knows where the user is. This is NOT a no-op: _turnLocation lives
    // for the activation, so without it a reminder firing after a located chat turn would still see
    // that turn's fix and have the model announce the user's position hours later, somewhere else.
    _turnLocation = null;

    if (!_state.State.ScheduledPrompts.TryGetValue(reminderName, out var info))
    {
        _logger.LogWarning(
            "Reminder '{Reminder}' fired for conversation {GrainKey} but no metadata was found.",
            reminderName, this.GetPrimaryKeyString());
        return;
    }

    await _agent.RunAsync([new ChatMessage(ChatRole.User, info.Prompt)], _session);

    var serializedSession = await _agent.SerializeSessionAsync(_session);
    _state.State.SerializedSession = JsonSerializer.Serialize(serializedSession);

    _state.State.ScheduledPrompts[reminderName] = info with { TimesFired = info.TimesFired + 1 };

    await _state.WriteStateAsync();
}
```

The whole flow, end to end:

```mermaid
sequenceDiagram
    participant U as User
    participant G as AgentGrain
    participant M as Model
    participant R as Orleans Reminder Service
    participant C as Cosmos

    U->>G: "remind me to stand up every 30 min"
    G->>M: turn + tool definitions
    M-->>G: tool call: schedule_prompt(...)
    G->>R: RegisterOrUpdateReminder("stand-up", 30m, 30m)
    G->>C: WriteStateAsync (session + ReminderInfo)
    G-->>U: "Reminder 'stand-up' scheduled…"

    Note over G: grain deactivates (idle)

    R->>G: ReceiveReminder("stand-up")<br/>(runtime reactivates)
    G->>C: read state → deserialize session
    G->>M: RunAsync(prompt as user message, session)
    M-->>G: "Time to stand up and stretch!"
    G->>C: WriteStateAsync (session grew by one turn)

    Note over U: hours later
    U->>G: opens conversation
    G-->>U: full history, including the fired turn
```

The grain being deactivated in the middle is the point. Nothing is holding the
conversation in memory waiting for 30 minutes to elapse — the reminder is a row in a
durable store, and Orleans reactivates the grain from Cosmos when it ticks. It works
across a deploy.

### Teaching the model *when* to use it

Tool descriptions get you tool-calling; they don't get you good judgement about
recurrence semantics, sensible reminder names, or how to phrase a prompt written for your
own future self. Agent42 loads a markdown skill file for that, injected via the Agent
Framework's context-provider mechanism:

```markdown
<!-- src/Agent42.Agents/Skills/scheduledprompt/SKILL.md -->
- They are backed by Orleans reminders, so they are **durable**: a reminder survives the
  agent being deactivated and the silo restarting, and it belongs to this conversation.
- When a reminder fires, its prompt arrives as a user message **while the user may be
  away**; answer it as a normal turn, addressed to the user, so it reads well when they
  come back.
- A reminder first fires after an initial delay and then **repeats on a fixed interval**;
  Orleans reminders always recur, there is no true one-shot.
- The smallest granularity Orleans supports is **one minute**, so both the initial delay
  and the repeat interval must be at least 1 minute.
```

Note that this is a *runtime constraint of Orleans* being explained to a language model in
prose. That's a genuinely odd thing to write, and it's also the most reliable way to stop
the agent promising the user a 10-second reminder.

---

## Three things that bit me

Presented in the spirit of saving you the debugging session.

**1. A private field on a grain lives for the *activation*, not the call.**

Agent42 has a `get_current_location` tool; the browser's coordinates ride the chat request
into a `_turnLocation` field, because a tool running server-side can't ask the browser for
a GPS fix mid-turn. It reads like per-call state. It isn't. `ReceiveReminder` is a
separate call on the *same activation*, so after any located chat turn, that field is
still populated — and a reminder firing hours later would confidently announce where the
user was that morning, from a different city.

Hence the `_turnLocation = null` on entry to `ReceiveReminder`, and a matching `finally`
in the chat path. There's a test pinning it. If you put per-turn state — *especially* PII —
in a grain field, clear it explicitly.

**2. Tool return values are conversation history.**

A `FunctionResultContent` stays in the session, which means it is re-serialized into the
state item every turn, re-sent to the model on every later turn, and persists forever. A
chatty tool doesn't bloat one reply; it bloats every subsequent one. Every tool in this
repo budgets what it *returns* (a fetched web page is capped at 8 KB of text, a search at
5 results × 300 chars).

**3. There's a ceiling, and you should know where it is.**

The session is one Cosmos item, and Cosmos items cap at 2 MB. A conversation that
approaches it fails on `WriteStateAsync` — *after* the model has already answered. That's
why image bytes live in blob storage with only a short reference in the session
([ADR 0004](../../.agentic/decisions/0004-attachments-in-blob.md)), and why the URL
allowlist is bounded with oldest-dropped-first.

This matters most for the "continuous agent" mode, where every chat with a given agent
collapses onto one grain and one unbounded history. It is a genuinely nice feature and it
is also a slow-motion wall. Know which of your conversations are unbounded.

---

## Does it scale?

Worth separating two questions that get conflated: *does the architecture scale*, and
*does this deployment scale*. The answers are different.

### What the shape gives you for free

Grain-per-conversation is close to an ideal sharding story. Conversations are
independent — no cross-conversation transactions, no fan-out reads, no shared mutable
state. That means the workload is embarrassingly partitionable, and Orleans partitions it
for you: activations spread across silos, the grain directory routes calls to whichever
silo owns an id, and adding a silo rebalances without you writing placement logic.

Reminders inherit the same property. The reminder service is cluster-wide and durable, so
ticks are distributed across silos rather than piling onto one scheduler node. Ten
thousand conversations each with a morning check-in is a spread load, not a thundering
herd on a single job runner.

Idle conversations cost nothing. Orleans deactivates grains after an idle period, which
drops the deserialized session from memory; the next message reactivates from Cosmos. The
working set is *active* conversations, not *total* conversations — and for a chat
workload those numbers differ by orders of magnitude.

### Where it actually bites

**Every turn rewrites the whole conversation.** This is the one I'd flag hardest. The
session is a single Cosmos item, so persisting turn *n* writes the entire history, not a
delta:

```csharp
var serializedSession = await _agent.SerializeSessionAsync(_session);
_state.State.SerializedSession = JsonSerializer.Serialize(serializedSession);
await _state.WriteStateAsync();
```

Write cost per turn is therefore O(conversation length), and total write volume over a
conversation is O(n²). At 2 MB — the ceiling from earlier — you are writing 2 MB to Cosmos
for a one-line reply, burning RUs proportional to history size. Append-only event storage
would fix the asymptotics at the cost of a replay-on-activate step. For a personal
project with human-length conversations this is comfortably in the "don't care" zone, but
it is the first thing I'd change under real multi-tenant load.

**A hot conversation is a hard serialization point.** Single-writer is the feature that
buys you concurrency safety, and it is also a ceiling: one conversation cannot go faster
than one grain. That's fine — a human types slowly, and the model call dominates anyway —
but it means "scale" here means *more conversations in parallel*, never *one conversation
faster*.

**The model provider is the real bottleneck.** Long before Orleans strains, you hit the
token-per-minute quota on the deployment. The actor tier scales horizontally on cheap
compute; the thing it's fronting does not. Any capacity planning for a system like this
is really capacity planning for the model endpoint.

**Reminders keep grains warm.** A conversation with a 30-minute reminder reactivates every
30 minutes forever, each tick costing a state read, a model call, and a state write.
That's a standing cost per scheduled prompt, not a one-off — and recurring-by-default (no
true one-shot) means it accrues until someone cancels. Cheap per conversation; worth
counting if you had a million of them.

### Where this deployment actually is

Agent42 today runs on **exactly one replica**:

```bicep
@description('Minimum replica count. Orleans localhost clustering (used by this single-instance deployment) only supports one instance.')
param minReplicas int   // defaults to 1 in main.bicep — as does maxReplicas
```

because clustering falls back to `UseLocalhostClustering()` when no membership provider is
configured:

```csharp
if (string.IsNullOrEmpty(builder.Configuration["Orleans:Clustering:ProviderType"]))
{
    silo.UseLocalhostClustering();
}
```

So: none of the horizontal scaling above is switched on. But the gap is narrower than it
looks, and deliberately so — **both durable stores are already cluster-ready**. Grain state
is in Cosmos, and so are reminders:

```csharp
silo.UseCosmosReminderService(options =>
{
    options.DatabaseName = "agent42";
    options.ContainerName = "reminders";
    options.IsResourceCreationEnabled = false;
});
```

Nothing durable lives in process memory. Going multi-replica is therefore a *membership
provider* change — point clustering at Cosmos or Azure Table Storage, raise
`maxReplicas` — not a re-architecture. That's the practical payoff of putting state in a
grain store from day one rather than reaching for an in-memory cache: the single-replica
constraint is a config decision I haven't needed to revisit, not a design I'd have to
unwind.

## Was it worth it?

The honest cost of this design is a co-hosted Orleans silo and a clustering story — real
operational surface for a personal project, and, as above, surface I've only partly paid
for.

What you get back is that the two hardest features on the list — durable memory and
durable scheduling — turned out to be mostly *free*, because they are the actor model's
native strengths. Memory is `DeserializeSessionAsync` in `OnActivateAsync`. Scheduling is
`this.RegisterOrUpdateReminder`. Concurrency safety isn't code at all; it's a property of
the runtime.

The general lesson generalises past this repo: **when your agent needs identity, memory,
and a clock, you are describing an actor.** The Agent Framework is a good fit for the
inside of the turn precisely because it stays out of the way about state — hand it a
serialized session and it hands you a conversation. Let the actor runtime own everything
outside the turn.

---

*Agent42 is a personal project: .NET 10, Orleans 10.2, Microsoft Agent Framework 1.13,
Aspire for local orchestration, vanilla-JS frontend, deployed to Azure Container Apps.
Architecture decisions live in `.agentic/decisions/` as ADRs, and the traps above live in
`.agentic/gotchas.md` — because the code can't express them.*
