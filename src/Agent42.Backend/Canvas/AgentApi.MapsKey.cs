using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>The body of <c>PUT /api/maps-key</c>. The key is write-only: it is encrypted and never echoed.</summary>
public record MapsKeyRequest(string? ApiKey);

/// <summary>The GET/PUT/DELETE response: whether a key is stored, never the key (ADR 0167).</summary>
public record MapsKeyStatus(bool HasKey);

/// <summary>
/// The per-user Google Maps key endpoints (ADR 0167), modelled on the web-search key endpoints (ADR 0157): the API encrypts a
/// key before the grain and a response carries only <c>hasKey</c>. The canvas map widget renders with this key, never an
/// operator key. The key is never logged and never placed in a URL we log.
/// </summary>
public static partial class AgentApi
{
    private const int MaxMapsKeyLength = 512;

    private static void MapMapsKeyEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/maps-key", async (IGrainFactory grains, HttpContext http) =>
            Results.Json(await MapsKeyStatusAsync(grains, http.GetUserId())));

        app.MapPut("/api/maps-key", async (MapsKeyRequest request, IProviderSecretProtector protector, IGrainFactory grains, HttpContext http) =>
        {
            var key = request.ApiKey?.Trim();
            if (string.IsNullOrEmpty(key) || key.Length > MaxMapsKeyLength)
            {
                return Results.Text(
                    $"Give an API key of at most {MaxMapsKeyLength} characters.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
            }

            await grains.GetGrain<IUserMapsConfigGrain>(http.GetUserId()).SetKeyAsync(protector.Protect(key));
            return Results.Json(await MapsKeyStatusAsync(grains, http.GetUserId()));
        });

        app.MapDelete("/api/maps-key", async (IGrainFactory grains, HttpContext http) =>
        {
            await grains.GetGrain<IUserMapsConfigGrain>(http.GetUserId()).ClearKeyAsync();
            return Results.Json(await MapsKeyStatusAsync(grains, http.GetUserId()));
        });
    }

    private static async Task<MapsKeyStatus> MapsKeyStatusAsync(IGrainFactory grains, string userId) =>
        new((await grains.GetGrain<IUserMapsConfigGrain>(userId).GetAsync()).HasKey);
}
