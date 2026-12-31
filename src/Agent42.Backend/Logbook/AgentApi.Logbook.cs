using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>The logbook's endpoints (ADR 0185): the signed-in user's own entries, never on a share link or a public path.</summary>
public static partial class AgentApi
{
    private const int MaxLogbookSearch = 200;

    private static void MapLogbookEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/logbook", ListLogbook);
        app.MapGet("/api/logbook/{id}", GetLogbookEntry);
        app.MapPost("/api/logbook/seen", MarkLogbookSeen);
        app.MapPost("/api/logbook/{id}/pin", PinLogbookEntry);
        app.MapDelete("/api/logbook/{id}", DeleteLogbookEntry);
        app.MapDelete("/api/logbook", ClearLogbook);
    }

    private sealed record LogbookSeenRequest(DateTimeOffset At);

    private static async Task<IResult> ListLogbook(
        IGrainFactory grains, HttpContext http, string? before, string? q, string? kind, string? outcome, string? project, int? limit)
    {
        var cursor = string.IsNullOrEmpty(before) ? null : LogbookCursor.Parse(before);
        if ((cursor is null && !string.IsNullOrEmpty(before)) || q?.Length > MaxLogbookSearch)
        {
            return Results.Json(new { error = "Invalid 'before' or 'q'." }, statusCode: StatusCodes.Status400BadRequest);
        }

        var filter = new LogbookQuery(Filter(q), Filter(kind), Filter(outcome), Filter(project), null, null, 0);
        return Results.Json(await LogbookReader.ReadAsync(
            grains, http.GetUserId(), filter, cursor, Math.Clamp(limit ?? LogbookReader.DefaultLimit, 1, LogbookReader.MaxLimit)));

        static string? Filter(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static async Task<IResult> GetLogbookEntry(string id, IGrainFactory grains, HttpContext http)
        => LogbookMonths.OfId(id) is { } month && await grains.Month(http.GetUserId(), month).GetAsync(id) is { } entry
            ? Results.Json(entry)
            : LogbookNotFound();

    private static async Task<IResult> MarkLogbookSeen(LogbookSeenRequest request, IGrainFactory grains, HttpContext http)
    {
        await grains.GetGrain<ILogbookGrain>(http.GetUserId()).MarkSeenAsync(request.At);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteLogbookEntry(string id, IGrainFactory grains, HttpContext http)
        => LogbookMonths.OfId(id) is { } month && await grains.Month(http.GetUserId(), month).RemoveAsync(id)
            ? Results.NoContent()
            : LogbookNotFound();

    private static async Task<IResult> ClearLogbook(IGrainFactory grains, HttpContext http)
    {
        await grains.GetGrain<ILogbookGrain>(http.GetUserId()).ClearAsync();
        return Results.NoContent();
    }

    private static IResult LogbookNotFound() => Results.Json(new { error = "No such entry." }, statusCode: StatusCodes.Status404NotFound);
}
