using System.Text.Json;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// The owner's answer to a question (ADR 0168): <c>rev</c> is the widget revision the card was drawn from (a mismatch is a 409), <c>answer</c>
/// the choice id (a string) or the form values (an object), <c>declined</c> true to decline instead.
/// </summary>
public sealed record CanvasAnswerRequest(int Rev, JsonElement? Answer, bool Declined);

/// <summary>The stored answer of a question for the owner's read-only "Answered: ..." display. <see cref="Answer"/> is the canonical answer JSON.</summary>
public sealed record CanvasAnswerResponse(string State, JsonElement? Answer, int AnsweredRev, DateTimeOffset? AnsweredUtc, DateTimeOffset ExpiresUtc);

/// <summary>
/// The owner routes of the question widget (ADR 0168). Easy Auth default-deny (not on <c>excludedPaths</c>), every call scoped by
/// <c>GetUserId()</c> and an <see cref="CanvasAuthorKind.Owner"/> author, so another user's canvas is a 404 and no agent, chat or share
/// viewer has a way here. The write-protection is that the body is JSON (a cross-site form cannot send one without CORS) and, in Entra
/// mode, the cross-site gate; <c>/canvas/</c> also carries <c>frame-ancestors 'self'</c> against clickjacking. The service is resolved
/// through <see cref="IServiceProvider"/> (rule 7).
/// </summary>
public static partial class AgentApi
{
    private static void MapCanvasQuestionEndpoints(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/canvases/{id}/widgets/{widgetId}/answer", AnswerCanvasQuestion);
        app.MapGet("/api/canvases/{id}/widgets/{widgetId}/answer", GetCanvasQuestionAnswer);
    }

    private static async Task<IResult> AnswerCanvasQuestion(
        string id, string widgetId, CanvasAnswerRequest request, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.AnswerQuestionAsync(http.GetUserId(), CanvasOwner(http), id, widgetId, request.Rev, request.Answer, request.Declined),
                ToChangeResponse);

    private static async Task<IResult> GetCanvasQuestionAnswer(string id, string widgetId, IServiceProvider services, HttpContext http)
        => services.GetService<CanvasService>() is not { } canvases
            ? CanvasUnavailable()
            : CanvasReply(
                await canvases.GetAnswerAsync(http.GetUserId(), CanvasOwner(http), id, widgetId),
                a => new CanvasAnswerResponse(
                    a.Status, a.AnswerJson is null ? null : JsonDocument.Parse(a.AnswerJson).RootElement.Clone(), a.AnsweredRev, a.AnsweredUtc, a.ExpiresUtc));
}
