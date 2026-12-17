using Agent42.Agents;
using Microsoft.Extensions.Logging;

namespace Agent42.Backend;

/// <summary>The body of PUT /api/agents/{id}/evals: the whole case list of one agent (ADR 0172).</summary>
public sealed record EvalCasesRequest(List<EvalCase>? Cases);

/// <summary>The body of POST /api/agents/{id}/evals/run: an optional single case and an optional repeat override.</summary>
public sealed record EvalRunRequestBody(string? CaseId = null, int? Repeats = null);

/// <summary>What GET returns: the cases and the caps the editor enforces, so the UI never hardcodes them.</summary>
public sealed record EvalCasesResponse(IReadOnlyList<EvalCase> Cases, EvalLimitsInfo Limits, IReadOnlyList<string> AssertionKinds);

public sealed record EvalLimitsInfo(
    int MaxCases, int MaxPromptChars, int MaxAssertions, int MaxRepeats, int MaxRunsPerRequest);

/// <summary>
/// Owner endpoints for per-agent evals (ADR 0172). On the signed-in session, <c>GetUserId()</c>, like <c>/api/agents</c>.
/// Deliberately NOT key-authenticated and NOT in <see cref="PublicPaths"/> (rule 4): a holder of an agent key (ADR 0022/0070)
/// must not run the owner's evals. Another user's agent id is a 404, since the registry is keyed by the caller.
/// </summary>
public static partial class AgentApi
{
    private static void MapAgentEvalEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/agents/{id}/evals", async (string id, IGrainFactory grains, HttpContext http) =>
        {
            var registry = grains.GetGrain<IAgentRegistryGrain>(http.GetUserId());
            return await registry.GetAsync(id) is null
                ? Results.NotFound()
                : Results.Json(new EvalCasesResponse(
                    await registry.GetEvalCasesAsync(id),
                    new EvalLimitsInfo(
                        EvalLimits.MaxCasesPerAgent, EvalLimits.MaxPromptChars, EvalLimits.MaxAssertionsPerCase,
                        EvalLimits.MaxRepeats, EvalLimits.MaxRunsPerRequest),
                    EvalAssertionKinds.All));
        });

        app.MapPut("/api/agents/{id}/evals", async (string id, EvalCasesRequest request, IGrainFactory grains, HttpContext http) =>
        {
            var registry = grains.GetGrain<IAgentRegistryGrain>(http.GetUserId());
            if (await registry.GetAsync(id) is null)
            {
                return Results.NotFound();
            }

            var result = await registry.SetEvalCasesAsync(id, request.Cases ?? []);
            return result.Error is { } error
                ? Results.Text(error, "text/plain", statusCode: StatusCodes.Status400BadRequest)
                : Results.Json(result.Cases);
        });

        app.MapPost("/api/agents/{id}/evals/run", RunAgentEvalsAsync);
    }

    private static async Task<IResult> RunAgentEvalsAsync(
        string id, EvalRunRequestBody? body, IGrainFactory grains, IServiceProvider services, HttpContext http,
        ILoggerFactory loggers)
    {
        var userId = http.GetUserId();
        var registry = grains.GetGrain<IAgentRegistryGrain>(userId);
        if (await registry.GetAsync(id) is not { } agent)
        {
            return Results.NotFound();
        }

        if (body?.Repeats is < 1 or > EvalLimits.MaxRepeats)
        {
            return Results.Text($"Repeats must be between 1 and {EvalLimits.MaxRepeats}.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
        }

        var cases = (await registry.GetEvalCasesAsync(id))
            .Where(c => body?.CaseId is null || c.Id == body.CaseId)
            .ToList();
        var report = await AgentEvalRunner.RunAsync(
            grains, services, new EvalRunRequest(userId, agent, cases, body?.Repeats),
            logger: loggers.CreateLogger("Agent42.AgentEvals"));

        // A refusal ran nothing: busy is a conflict, everything else is a request the caller can change.
        return report.Refusal is { } refusal
            ? Results.Text(refusal, "text/plain", statusCode: AgentEvalRunner.IsRunning(userId) && refusal.Contains("in progress", StringComparison.Ordinal)
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status400BadRequest)
            : Results.Json(report);
    }
}
