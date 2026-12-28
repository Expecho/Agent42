using Agent42.Agents;
using Agent42.Backend;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Storage;
using Orleans.TestingHost;

namespace Agent42.Tests;

/// <summary>
/// Configures a TestCluster silo with in-memory stand-ins for the Cosmos DB grain
/// storage and reminder service used in production, and a deterministic fake chat
/// client so agent tests run without a real model.
/// </summary>
public sealed class TestSiloConfigurator : ISiloConfigurator
{
    /// <summary>The fully-capable model the grain tests run on unless they pick another.</summary>
    public const string DefaultModel = "fake-model";

    /// <summary>How long a client tool waits for its browser in the test silo (ADR 0089); see the registration.</summary>
    public static readonly TimeSpan ClientToolWait = TimeSpan.FromSeconds(3);

    /// <summary>A model that supports neither tools nor vision — the degraded path of ADR 0013.</summary>
    public const string NoToolsNoVisionModel = "fake:text-only";

    /// <summary>A tools-capable model that cannot see images, so the two gates can be told apart.</summary>
    public const string NoVisionModel = "fake:blind";

    /// <summary>A model on the Responses API (ADR 0014): reaches OpenAI's hosted server-side tools.</summary>
    public const string HostedToolsModel = "fake:responses";

    /// <summary>A model with Anthropic-style provider-side web search (ADR 0156): the grain sets the per-request flag.</summary>
    public const string HostedSearchModel = "fake:hostedsearch";

    /// <summary>
    /// An image-generation model (ADR 0020): picking it produces an image, not a chat reply. Declared
    /// tools-capable ONLY so AC9 can interleave a real tool turn before the image turn without the switch-to-
    /// image-model strip collapsing it — a real image provider declares no tools, but the id-keyed strip/restore
    /// under test is orthogonal to tool-stripping, and a preserved non-1:1 assistant structure is what makes
    /// that test non-vacuous. Not vision-capable: an image model consumes images via the edit API, not a URL.
    /// </summary>
    public const string ImageModel = "fake:image";

    /// <summary>
    /// This is the ONLY IChatClientFactory the grain tests get, so the capability predicate lives here:
    /// without it every model would report itself fully capable and the grain's degraded paths (no
    /// tools, no load_skill, images withheld) would be untestable.
    /// </summary>
    public static ModelCapabilities Capabilities(string? modelId) => modelId switch
    {
        NoToolsNoVisionModel => new ModelCapabilities(SupportsTools: false, SupportsVision: false),
        NoVisionModel => new ModelCapabilities(SupportsTools: true, SupportsVision: false),
        HostedToolsModel => ModelCapabilities.Full with { SupportsHostedTools = true },
        HostedSearchModel => ModelCapabilities.Full with { SupportsHostedWebSearch = true },
        ImageModel => new ModelCapabilities(
            SupportsTools: true, SupportsVision: false, SupportsImageGeneration: true),
        _ => ModelCapabilities.Full,
    };

    public void Configure(ISiloBuilder siloBuilder)
    {
        siloBuilder.AddMemoryGrainStorage(AgentGrain.StorageProviderName);
        // Re-registered under the same name with a recorder in front of the memory store, so the persist-order tests
        // (cc-08) can see WHEN the state is written relative to the search calls. The last registration wins.
        siloBuilder.ConfigureServices(services => services.AddKeyedSingleton<IGrainStorage>(
            AgentGrain.StorageProviderName,
            (sp, name) => new RecordingGrainStorage(MemoryGrainStorageFactory.Create(sp, (string)name!))));
        siloBuilder.UseInMemoryReminderService();
        // Inert unless a webhook grain's key carries its marker (ADR 0094 delete-order test).
        siloBuilder.AddIncomingGrainCallFilter<FailingWebhookClearFilter>();
        siloBuilder.ConfigureServices(services =>
        {
            // Registered as its concrete type too (single instance) so a suggestion-gating test can read
            // FakeChatClient.SuggestionCalls from each silo's container — mirrors RecordingPushNotificationSender.
            services.AddSingleton<FakeChatClient>();
            services.AddSingleton<IChatClient>(sp => sp.GetRequiredService<FakeChatClient>());
            // The image generator (ADR 0020) the ImageModel resolves to: echoes the edit input back and
            // returns a large recognizable PNG for text-to-image, so a test can tell the branches apart and
            // prove the bytes never enter the session.
            // Registered as its concrete type too, so a test can fail or hold it on each silo (ADR 0138).
            services.AddSingleton<ProbeImageGenerator>();
            services.AddSingleton<IImageGenerationService>(sp => sp.GetRequiredService<ProbeImageGenerator>());
            services.AddSingleton<IChatClientFactory>(sp =>
                new SingleChatClientFactory(
                    sp.GetRequiredService<IChatClient>(),
                    DefaultModel,
                    capabilities: Capabilities,
                    imageGenerator: sp.GetRequiredService<IImageGenerationService>(),
                    // The deterministic embedding generator + a stub id, so the grain's document retrieval
                    // (which resolves its generator from this factory) round-trips offline (ADR 0007/0018).
                    embeddingGenerator: sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                    defaultEmbeddingModelId: "offline-embed",
                    // Every turn prices as Claude Sonnet 4.6 (ADR 0110), so Done_PricesTurn can check the money.
                    pricingIdentity: (ModelPricing.AnthropicKind, "claude-sonnet-4-6")));
            // The grain resolves its factory through the per-user seam (ADR 0018); offline/tests have no
            // overlay store, so the single fake factory stands in for every user.
            // Counted, so a test can see when a grain reloads its providers (the Auto router does, before it switches models).
            services.AddSingleton<CountingChatClientFactoryProvider>(sp =>
                new CountingChatClientFactoryProvider(new SingleUserChatClientFactoryProvider(sp.GetRequiredService<IChatClientFactory>())));
            services.AddSingleton<IUserChatClientFactoryProvider>(sp => sp.GetRequiredService<CountingChatClientFactoryProvider>());
            // The Auto router port (ADR 0137): none until a test sets one, so a user without a router is the default shape.
            // Registered as its concrete type too so a test can set the router on each silo.
            services.AddSingleton<FakeModelRouterProvider>();
            services.AddSingleton<IUserModelRouterProvider>(sp => sp.GetRequiredService<FakeModelRouterProvider>());
            // The grain resolves its MCP tools through the per-user seam (config-driven remote MCP servers).
            // Registered as its concrete type too, so a test can fetch it from the silo container and set
            // its Tools to exercise the mcp gate (mirrors SwitchableChatClientFactoryProvider).
            services.AddSingleton<SingleUserMcpToolProvider>();
            services.AddSingleton<IUserMcpToolProvider>(sp => sp.GetRequiredService<SingleUserMcpToolProvider>());
            // The retention clock (ADR 0016's window). Registered as its concrete type too so a test can
            // fetch it from the silo container and move the wall clock forward; the grain takes it through
            // an OPTIONAL ctor parameter, so a host that registers none still activates — this registration
            // is what tests need, not what the grain needs.
            services.AddSingleton<TestTimeProvider>();
            services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<TestTimeProvider>());
            // Client-tool waits (ADR 0089), shortened so the timeout path runs in seconds rather than two
            // minutes. Optional in the grain like the clock above; a test that answers does so at once.
            services.AddSingleton(new ClientToolTimeouts(ClientToolWait, ClientToolWait));
            services.AddSingleton<ISkillPackageStore, InMemorySkillPackageStore>();
            services.AddSingleton<IUserSkillProvider, UserSkillProvider>();
            // Push sender (ADR 0028): the recording stand-in, registered as its concrete type too so a
            // behavioural test can read what the async reply paths pushed. Every AgentGrain host needs a
            // sender registered or activation fails.
            services.AddSingleton<RecordingPushNotificationSender>();
            services.AddSingleton<IPushNotificationSender>(sp => sp.GetRequiredService<RecordingPushNotificationSender>());
            // Webhook sender (ADR 0094): the recording stand-in, registered as its concrete type so a test can read
            // what the webhook grain sent. Every AgentWebhookGrain host needs one registered or activation fails.
            services.AddSingleton<RecordingAgentWebhookSender>();
            services.AddSingleton<IAgentWebhookSender>(sp => sp.GetRequiredService<RecordingAgentWebhookSender>());
            // Chat delivery (ADR 0111): the recording stand-in, registered as its concrete type so a test can read what
            // an away reply or notification delivered. Every AgentGrain host needs one registered or activation fails.
            services.AddSingleton<RecordingChatDeliverySender>();
            services.AddSingleton<IChatDeliverySender>(sp => sp.GetRequiredService<RecordingChatDeliverySender>());
            // Fleet launcher (ADR 0115): the recording stand-in, registered as its concrete type so a test can read what
            // start_fleet_task asked for. Every AgentGrain host needs one registered or activation fails.
            services.AddSingleton<FakeFleetLauncher>();
            services.AddSingleton<IFleetLauncher>(sp => sp.GetRequiredService<FakeFleetLauncher>());
            // The owner's end of the replica mailbox (ADR 0176): records which silo served a forwarded call.
            // The live-stream hubs and their cross-replica broadcast (ADR 0178), one set per silo like a replica has.
            services.AddSingleton<ReplicaBroadcast>();
            services.AddSingleton<IReplicaBroadcastSink>(sp => sp.GetRequiredService<ReplicaBroadcast>());
            services.AddSingleton<CanvasEventHub>();
            // The local bridge across replicas (ADR 0180): a registry per silo, the owner endpoint and the consumer client.
            services.AddSingleton<LocalBridgeRegistry>();
            services.AddSingleton<ReplicaBridgeEndpoint>();
            services.AddSingleton<IReplicaBridgeEndpoint>(sp => sp.GetRequiredService<ReplicaBridgeEndpoint>());
            services.AddSingleton<ReplicaBridgeClient>();
            services.AddSingleton<IReplicaBridgeSink>(sp => sp.GetRequiredService<ReplicaBridgeClient>());
            services.AddSingleton<OfficePresenceHub>();
            services.AddSingleton<FakeReplicaWorkEndpoint>();
            services.AddSingleton<IReplicaWorkEndpoint>(sp => sp.GetRequiredService<FakeReplicaWorkEndpoint>());
            // The canvas writer port (plan canvas-chat-push): the recording stand-in, registered as its concrete type so a test can read
            // what canvas_push asked for. The grain resolves it optionally; this host registers it so the tools can be driven.
            services.AddSingleton<FakeCanvasWriter>();
            services.AddSingleton<ICanvasWriter>(sp => sp.GetRequiredService<FakeCanvasWriter>());
            // The canvas idle-sweep port (ADR 0166 amendment, retention): records what a reminder tick asked for. The index grain resolves it
            // optionally; the real implementation lives in the Backend over CanvasService and is tested there.
            // The office's run presence (ADR 0184): optional to the grain; recorded so a test can see which runs it showed.
            services.AddSingleton<RecordingRunPresence>();
            services.AddSingleton<IRunPresence>(sp => sp.GetRequiredService<RecordingRunPresence>());
            services.AddSingleton<RecordingCanvasSweeper>();
            services.AddSingleton<ICanvasSweeper>(sp => sp.GetRequiredService<RecordingCanvasSweeper>());
            // Long-term memory (ADR 0056): the recording stand-in, registered as its concrete type too so a
            // test can read which bank recalled and retained. Every AgentGrain host must register a
            // HindsightIntegration or activation fails; a null Client means no provider is attached at all.
            services.AddSingleton<RecordingHindsightClient>();
            services.AddSingleton(sp => new HindsightIntegration(sp.GetRequiredService<RecordingHindsightClient>()));
            // The copilot agent kind: the in-process twin behind a recorder, registered as its concrete type too so a
            // test can read what the grain built. The grain resolves it optionally, so the other configurators need
            // none; this one does because the copilot tests run here.
            services.AddSingleton<RecordingCopilotAgentFactory>();
            services.AddSingleton<ICopilotAgentFactory>(sp => sp.GetRequiredService<RecordingCopilotAgentFactory>());
            // Process-global in-memory stores, shared with the endpoint DI container (constraint 10).
            services.AddSingleton<IAttachmentStore, InMemoryAttachmentStore>();
            // Document ingestion + retrieval stand-ins (ADR 0007): the grain resolves these to
            // search uploaded documents.
            services.AddDocumentRagFakes();
            // Web tools (ADR 0011): canned search + fetch, so the grain's tool path runs with no
            // SearXNG sidecar and no network.
            services.AddWebToolFakes();
            // The per-user web search resolver with a switchable page reader (ADR 0160); registered before AddAgent42Silo's TryAdd.
            services.AddSingleton<SwitchableWebSearchResolver>(sp => new SwitchableWebSearchResolver(sp.GetRequiredService<IWebSearch>()));
            services.AddSingleton<IUserWebSearchResolver>(sp => sp.GetRequiredService<SwitchableWebSearchResolver>());

            // Last: supplies the host-invariant services and fails the silo at startup, naming the type, if a grain
            // dependency above is missing (ADR 0105).
            services.AddAgent42Silo();
        });
    }
}
