using Agent42.Agents;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agent42.Backend;

/// <summary>Who asked for a map draw: the owner's own page, or a share-link viewer. Each has its own hourly budget (ADR 0167).</summary>
public enum CanvasMapSource
{
    Owner,
    Share,
}

/// <summary>The outcome of a map draw. <see cref="Status"/> is the HTTP status the route answers with.</summary>
public sealed record CanvasMapRenderResult(int Status, byte[]? Bytes = null, string? ContentType = null, string? Reason = null)
{
    public bool Ok => Bytes is not null;
}

/// <summary>
/// Two hourly render budgets per user, SEPARATE so a share-link holder sending cache-busting requests can only exhaust the share budget
/// and never makes the owner's own maps answer 429 (ADR 0167). Process-local (CLAUDE.md rule 12); the clock is injectable.
/// </summary>
public sealed class CanvasMapBudget(TimeProvider? clock = null, int ownerLimit = CanvasLimits.MaxOwnerMapRendersPerHour, int shareLimit = CanvasLimits.MaxShareMapRendersPerHour)
{
    private readonly CanvasWriteLimiter _owner = new(clock, ownerLimit, TimeSpan.FromHours(1));
    private readonly CanvasWriteLimiter _share = new(clock, shareLimit, TimeSpan.FromHours(1));

    /// <summary>Records one draw that is about to reach Google; false when <paramref name="userId"/> is over the budget of <paramref name="source"/>.</summary>
    public bool TryAcquire(CanvasMapSource source, string userId) => (source == CanvasMapSource.Owner ? _owner : _share).TryAcquire(userId);
}

/// <summary>
/// Draws a map widget with Google Static Maps and the USER's own key (ADR 0167). The key is decrypted here, appended to the request and
/// nowhere else: not logged, not in an exception message, not in a response. Never falls back to an operator key.
///
/// <para><b>Key hygiene, copied from <see cref="GoogleGeocoder"/>.</b> The key rides in the query string, so a failure logs the exception
/// TYPE only, never <c>ex.Message</c> (some HttpRequestException paths carry the request URI), and the OpenTelemetry HTTP client
/// instrumentation redacts the query to <c>?*</c> by default; <c>CanvasMapRenderTests</c> pins both against the production client
/// pipeline. The named client has no resilience pipeline (a retry would bill twice) and a 10 s timeout.</para>
///
/// <para>Every request that actually reaches Google is counted (<see cref="CanvasMapBudget"/>); a refusal before the call (no key, an
/// invalid widget) is not.</para>
/// </summary>
public sealed class CanvasMapRenderer(
    IHttpClientFactory httpFactory, IProviderSecretProtector protector, IGrainFactory grains, CanvasMapBudget budget, ILogger<CanvasMapRenderer> logger)
{
    /// <summary>Name of the DI-registered client.</summary>
    public const string HttpClientName = "google-static-maps";

    /// <summary>The API host. Config-pinned and never agent-supplied: half of the "not an SSRF sink" argument.</summary>
    public const string DefaultBaseAddress = "https://maps.googleapis.com";

    /// <summary>The most bytes of a response we accept (a 640x640 scale-2 image is well under this).</summary>
    public const int MaxImageBytes = 2 * 1024 * 1024;

    public async Task<CanvasMapRenderResult> RenderAsync(string userId, string content, CanvasMapSource source, CancellationToken cancellationToken)
    {
        if (!CanvasMapSpec.TryParse(content, out var spec, out _) || spec!.BuildRequestUri() is not { } requestUri)
        {
            return new CanvasMapRenderResult(StatusCodes.Status422UnprocessableEntity, Reason: "invalid");
        }

        var ciphertext = (await grains.GetGrain<IUserMapsConfigGrain>(userId).GetAsync()).KeyCiphertext;
        if (protector.Unprotect(ciphertext) is not { Length: > 0 } key)
        {
            return new CanvasMapRenderResult(StatusCodes.Status409Conflict, Reason: "no-key");
        }

        if (!budget.TryAcquire(source, userId))
        {
            CanvasMetrics.MapFailed("budget");
            return new CanvasMapRenderResult(StatusCodes.Status429TooManyRequests, Reason: "budget");
        }

        var result = await FetchAsync(requestUri + "&key=" + Uri.EscapeDataString(key), cancellationToken);
        if (result.Ok)
        {
            CanvasMetrics.MapRendered(source == CanvasMapSource.Owner ? "owner" : "share");
        }

        return result;
    }

    private async Task<CanvasMapRenderResult> FetchAsync(string requestUriWithKey, CancellationToken cancellationToken)
    {
        try
        {
            var http = httpFactory.CreateClient(HttpClientName);
            using var response = await http.GetAsync(requestUriWithKey, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // The status is safe to log; the URI is NOT (it carries the key).
                logger.LogWarning("Static Maps answered HTTP {StatusCode}; the map is unavailable.", (int)response.StatusCode);
                return Failed("google-" + (int)response.StatusCode);
            }

            if (response.Content.Headers.ContentLength > MaxImageBytes)
            {
                return Failed("oversize");
            }

            var bytes = await ReadBoundedAsync(response, cancellationToken);
            return bytes is null ? Failed("oversize")
                : SniffImage(bytes) is not { } type ? Failed("not-image")
                : new CanvasMapRenderResult(StatusCodes.Status200OK, bytes, type);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // ex.Message can carry the request URI (and so the key) on some HttpRequestException paths: log the type only.
            logger.LogWarning("Static Maps call threw {ExceptionType}; the map is unavailable.", ex.GetType().Name);
            return Failed("exception");
        }
    }

    private static CanvasMapRenderResult Failed(string reason)
    {
        CanvasMetrics.MapFailed(reason);
        return new CanvasMapRenderResult(StatusCodes.Status502BadGateway, Reason: reason);
    }

    // A bounded copy: Content-Length alone is not enough (it can be absent or wrong).
    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxImageBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        return buffer.ToArray();
    }

    /// <summary>The content type from the first bytes (never from the response header), or null when it is not png, jpeg or gif.</summary>
    public static string? SniffImage(byte[] b) => b switch
    {
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x47, 0x49, 0x46, 0x38, ..] => "image/gif",
        _ => null,
    };
}

/// <summary>Registration of the map renderer and its named client (ADR 0167).</summary>
public static class CanvasMapRegistration
{
    /// <summary>
    /// The named client has an explicit timeout and NO resilience pipeline: a retry would double-bill the user's key. <c>Maps:BaseAddress</c>
    /// exists for tests only (a loopback server); production uses <see cref="CanvasMapRenderer.DefaultBaseAddress"/>.
    /// </summary>
    public static void AddCanvasMaps(this IServiceCollection services, IConfiguration configuration)
    {
        var baseAddress = configuration["Maps:BaseAddress"] ?? CanvasMapRenderer.DefaultBaseAddress;
#pragma warning disable EXTEXP0001
        services.AddHttpClient(CanvasMapRenderer.HttpClientName, http =>
        {
            http.BaseAddress = new Uri(baseAddress);
            http.Timeout = TimeSpan.FromSeconds(10);
        })
            .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

        services.TryAddSingleton<CanvasMapBudget>();
        services.TryAddSingleton<CanvasMapRenderer>();
    }
}
