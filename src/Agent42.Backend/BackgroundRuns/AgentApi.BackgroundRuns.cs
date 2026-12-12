using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>The composer's "run in background" request (ADR 0165): the prompt, the chat it came from (for the result), and the model.</summary>
public record BackgroundRunRequest(string Message, string? OriginConversationId = null, string? Model = null);

/// <summary>The run a start created: its id is also its own conversation's id.</summary>
public record BackgroundRunStarted(string RunId, string ConversationId);

/// <summary>
/// Single-agent background-run endpoints (ADR 0165). The launcher is resolved optionally (the <c>/api/speech</c> pattern), so a host without
/// the service answers 503. Stopping a run reuses <c>POST /api/chat/{id}/stop</c> on its own conversation; this is not an Easy Auth
/// <c>excludedPaths</c> entry.
/// </summary>
public static partial class AgentApi
{
    private static void MapBackgroundRunEndpoints(IEndpointRouteBuilder app)
    {
        // The literal segment wins over POST /api/chat/{conversationId}, so "background" is never taken for a conversation id.
        app.MapPost("/api/chat/background", StartBackgroundRunAsync);

        // The user's runs, newest first: the sidebar marker and the origin chat's "running in background" row after a reload.
        app.MapGet("/api/chat/background", (IGrainFactory grains, HttpContext http) =>
            grains.GetGrain<IBackgroundRunRegistryGrain>(http.GetUserId()).ListAsync());
    }

    private static async Task<IResult> StartBackgroundRunAsync(BackgroundRunRequest request, HttpContext http)
    {
        var launcher = http.RequestServices.GetService<IBackgroundRunLauncher>();
        if (launcher is null or DisabledBackgroundRunLauncher)
        {
            return Results.Json(new { error = DisabledBackgroundRunLauncher.Unavailable }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > BackgroundRunToolLimits.MaxTaskChars)
        {
            return Results.BadRequest(new { error = $"Send a message of 1 to {BackgroundRunToolLimits.MaxTaskChars} characters." });
        }

        // The origin is a conversation id of THIS user (the grain key scopes it), never a path.
        var origin = request.OriginConversationId?.Trim() ?? "";
        if (origin.Contains('/'))
        {
            return Results.BadRequest(new { error = "originConversationId is not a conversation id." });
        }

        var result = await launcher.StartAsync(http.GetUserId(), origin, request.Message.Trim(), request.Model, http.RequestAborted);
        return result.RunId is { } runId
            ? Results.Json(new BackgroundRunStarted(runId, runId), statusCode: StatusCodes.Status202Accepted)
            : Results.Json(new { error = result.Error }, statusCode: StatusFor(result.Refusal));
    }

    private static int StatusFor(BackgroundRunRefusal refusal) => refusal switch
    {
        BackgroundRunRefusal.Disabled => StatusCodes.Status503ServiceUnavailable,
        BackgroundRunRefusal.UserBusy or BackgroundRunRefusal.NotAllowed => StatusCodes.Status409Conflict,
        BackgroundRunRefusal.AtCapacity => StatusCodes.Status429TooManyRequests,
        _ => StatusCodes.Status500InternalServerError,
    };
}
