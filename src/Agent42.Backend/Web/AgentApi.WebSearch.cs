using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>One provider in a <c>PUT /api/web-search</c> body (ADR 0157): its name and whether the user switched it on.</summary>
public record WebSearchOrderRequest(string Provider, bool Enabled);

/// <summary>The body of <c>PUT /api/web-search</c>: the order and toggles, and the Claude hosted-search switch (default on).</summary>
public record WebSearchSettingsRequest(IReadOnlyList<WebSearchOrderRequest>? Order, bool HostedClaude = true, bool AnyPublicUrl = false);

/// <summary>The body of <c>PUT /api/web-search/keys/{provider}</c>. The key is write-only: it is encrypted and never echoed.</summary>
public record WebSearchKeyRequest(string? ApiKey);

/// <summary>One provider in the GET response. Carries <c>hasKey</c> and <c>operatorKey</c> (a bool), never a key value.</summary>
public record WebSearchProviderView(string Provider, bool Keyed, bool Enabled, bool Active, bool HasKey, bool OperatorKey);

/// <summary>
/// The signed-in user's web-search settings (ADR 0157). <c>searxngForcedOn</c> says the user's "SearXNG off" is being
/// ignored because no enabled keyed provider has a key; <c>saved</c> says anything was ever saved (else the operator's
/// configuration applies).
/// </summary>
public record WebSearchSettingsResponse(
    IReadOnlyList<WebSearchProviderView> Order, bool HostedClaude, bool SearxngForcedOn, bool Saved, bool AnyPublicUrl = false);

/// <summary>
/// The per-user web-search settings endpoints (ADR 0157): the order and enable toggle of Tavily, Firecrawl and SearXNG, the
/// user's own write-only API keys, and the Claude hosted-search switch. The shape follows the model-provider overlay
/// (<c>AgentApi.Models.cs</c>): the API encrypts a key before the grain, and a response carries only <c>hasKey</c>.
///
/// <para>The operator configuration is read through an optional <c>GetService</c> (rule 7), so a host that has none (a test API
/// host) reports an operator with no keys. Base URLs are fixed constants, so a saved key is not an SSRF sink.</para>
/// </summary>
public static partial class AgentApi
{
    private const int MaxWebSearchKeyLength = 512;

    private static void MapWebSearchSettingsEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/web-search", async (IGrainFactory grains, IProviderSecretProtector protector, IServiceProvider services, HttpContext http) =>
            Results.Json(await WebSearchViewAsync(grains, protector, services, http.GetUserId())));

        app.MapPut("/api/web-search", async (
            WebSearchSettingsRequest request, IGrainFactory grains, IProviderSecretProtector protector, IServiceProvider services, HttpContext http) =>
        {
            var grain = grains.GetGrain<IUserWebSearchConfigGrain>(http.GetUserId());
            if (!TryNormalizeOrder(request.Order, out var order, out var orderError))
            {
                return Results.Text(orderError, "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            var candidate = (await grain.GetAsync()) with { Order = order, HostedClaudeDisabled = !request.HostedClaude };
            var plan = WebSearchPlan.Compute(candidate, OperatorConfig(services), protector.Unprotect);
            if (plan.SearxngForcedOn)
            {
                return Results.Text(
                    "SearXNG can only be switched off while an enabled provider has an API key. Add a key and enable that provider first.",
                    "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            await grain.SaveSettingsAsync(order, request.HostedClaude, request.AnyPublicUrl);
            return Results.Json(await WebSearchViewAsync(grains, protector, services, http.GetUserId()));
        });

        app.MapPut("/api/web-search/keys/{provider}", async (
            string provider, WebSearchKeyRequest request, IProviderSecretProtector protector, IGrainFactory grains,
            IServiceProvider services, HttpContext http) =>
        {
            var name = provider.Trim().ToLowerInvariant();
            if (!WebSearchProviders.IsKeyed(name))
            {
                return Results.Text("Unknown provider.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            var key = request.ApiKey?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > MaxWebSearchKeyLength)
            {
                return Results.Text(
                    $"Give an API key of at most {MaxWebSearchKeyLength} characters.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            await grains.GetGrain<IUserWebSearchConfigGrain>(http.GetUserId()).SetKeyAsync(name, protector.Protect(key));
            return Results.Json(await WebSearchViewAsync(grains, protector, services, http.GetUserId()));
        });

        app.MapDelete("/api/web-search/keys/{provider}", async (
            string provider, IProviderSecretProtector protector, IGrainFactory grains, IServiceProvider services, HttpContext http) =>
        {
            var name = provider.Trim().ToLowerInvariant();
            if (!WebSearchProviders.IsKeyed(name))
            {
                return Results.Text("Unknown provider.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            await grains.GetGrain<IUserWebSearchConfigGrain>(http.GetUserId()).ClearKeyAsync(name);
            return Results.Json(await WebSearchViewAsync(grains, protector, services, http.GetUserId()));
        });
    }

    private static WebSearchOperatorConfig OperatorConfig(IServiceProvider services) =>
        services.GetService<WebSearchOperatorConfig>()
        ?? new WebSearchOperatorConfig(WebSearchChainRegistration.ParseOrder(null, out _), [], new Dictionary<string, string>());

    private static async Task<WebSearchSettingsResponse> WebSearchViewAsync(
        IGrainFactory grains, IProviderSecretProtector protector, IServiceProvider services, string userId)
    {
        var config = await grains.GetGrain<IUserWebSearchConfigGrain>(userId).GetAsync();
        var plan = WebSearchPlan.Compute(config, OperatorConfig(services), protector.Unprotect);
        return new WebSearchSettingsResponse(
            [.. plan.Entries.Select(e => new WebSearchProviderView(
                e.Provider, WebSearchProviders.IsKeyed(e.Provider), e.Enabled, e.Active, e.HasUserKey, e.HasOperatorKey))],
            plan.HostedClaude, plan.SearxngForcedOn, Saved: config.Version > 0, AnyPublicUrl: config.AnyPublicUrlAllowed);
    }

    // Names are lower-cased; an unknown or duplicate name is a client bug and is refused, not silently dropped.
    private static bool TryNormalizeOrder(
        IReadOnlyList<WebSearchOrderRequest>? request, out IReadOnlyList<WebSearchOrderEntry> order, out string error)
    {
        var entries = new List<WebSearchOrderEntry>();
        order = entries;
        error = "";
        foreach (var item in request ?? [])
        {
            var name = (item.Provider ?? string.Empty).Trim().ToLowerInvariant();
            if (!WebSearchProviders.IsKnown(name))
            {
                error = $"Unknown provider '{name}'.";
                return false;
            }

            if (entries.Any(e => e.Provider == name))
            {
                error = $"Provider '{name}' is listed twice.";
                return false;
            }

            entries.Add(new WebSearchOrderEntry(name, item.Enabled));
        }

        return true;
    }
}
