using System.Net;
using System.Text.RegularExpressions;
using Agent42.Agents;
using Microsoft.Extensions.FileProviders;

namespace Agent42.Backend;

/// <summary>
/// Serves the public viewer at <c>/shared/{title-slug}/{preview-id}/</c> with the link-preview tags filled in, so a chat
/// app's crawler (which never sees the URL fragment that holds the token, ADR 0035) can show a title and the first
/// prompt. The preview id is the token's SHA-256, which is already the directory key: it cannot be reversed into the
/// token and cannot open <c>/api/share/*</c>, but it is enough to resolve the conversation for a PREVIEW. A revoked or
/// unknown id gets the generic page, so the response does not tell a probe whether a link ever existed.
/// <para>Middleware, not a route: routing ignores the trailing slash, so a <c>/shared/{slug}</c> endpoint would also
/// match <c>/shared/viewer.js</c> and make the static-file middleware step aside, and the regex route constraint is not
/// available on the slim host the tests use. Placed AFTER <c>UseStaticFiles</c>, a real asset always wins. Public by
/// construction (<c>/shared/*</c> is excluded from Easy Auth, ADR 0042) and every inserted value is HTML-encoded.</para>
/// </summary>
public static partial class SharedViewerPreview
{
    private const string Prefix = "/shared/";
    private const string GenericTitle = "Shared conversation — Agent 42";
    private const string GenericDescription = "A read-only conversation shared from Agent 42.";
    private const string ImagePath = "/shared/og.png";
    public const int DescriptionLength = 160;

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex PreviewIdPattern();

    public static IApplicationBuilder UseSharedViewerPreview(this IApplicationBuilder app)
        => app.Use(async (context, next) =>
        {
            var parsed = Parse(context.Request);
            var file = parsed is null
                ? null
                : context.RequestServices.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider.GetFileInfo("shared/index.html");
            if (parsed is not { } route || file is not { Exists: true })
            {
                await next(context);
                return;
            }

            var preview = await ResolveAsync(context.RequestServices.GetService<IGrainFactory>(), route.PreviewId)
                ?? new Preview(ShareSlug.ToTitle(route.Slug) ?? "Shared conversation", GenericDescription);
            var origin = $"{context.Request.Scheme}://{context.Request.Host}";
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(await RenderAsync(file, preview, origin), context.RequestAborted);
        });

    internal readonly record struct Route(string Slug, string? PreviewId);

    internal sealed record Preview(string Title, string Description);

    // "/shared/<slug>/" or "/shared/<slug>/<64 hex>/" on a GET or HEAD, else null.
    internal static Route? Parse(HttpRequest request)
    {
        var path = request.Path.Value;
        if ((!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            || path is null || !path.StartsWith(Prefix, StringComparison.Ordinal) || !path.EndsWith('/'))
        {
            return null;
        }

        var segments = path[Prefix.Length..^1].Split('/');
        if (segments.Length is 0 or > 2 || ShareSlug.ToTitle(segments[0]) is null)
        {
            return null;
        }

        if (segments.Length == 1)
        {
            return new Route(segments[0], null);
        }

        return PreviewIdPattern().IsMatch(segments[1]) ? new Route(segments[0], segments[1]) : null;
    }

    // Title and first prompt of the conversation the id points at, or null (no grains in this host, unknown or revoked id).
    private static async Task<Preview?> ResolveAsync(IGrainFactory? grains, string? previewId)
    {
        if (grains is null || previewId is null)
        {
            return null;
        }

        var target = await grains.GetGrain<IShareLinkDirectoryGrain>(previewId).ResolveAsync();
        if (target is null)
        {
            return null;
        }

        var title = (await grains.GetGrain<IConversationIndexGrain>(target.UserId).GetConversationsAsync())
            .FirstOrDefault(c => c.Id == target.ConversationId)?.Title;
        var turns = await grains.GetGrain<IAgentGrain>(AgentApi.AgentKey(target.UserId, target.ConversationId)).GetHistoryAsync();
        var firstPrompt = turns.FirstOrDefault(t => t.Role == "user" && !string.IsNullOrWhiteSpace(t.Text))?.Text;
        return new Preview(
            string.IsNullOrWhiteSpace(title) ? "Shared conversation" : title.Trim(),
            Snippet(firstPrompt) ?? GenericDescription);
    }

    /// <summary>The prompt on one line, cut to <see cref="DescriptionLength"/> characters with an ellipsis, or null when empty.</summary>
    public static string? Snippet(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = WhitespaceRun().Replace(text, " ").Trim();
        return line.Length <= DescriptionLength ? line : line[..(DescriptionLength - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    private static async Task<string> RenderAsync(IFileInfo file, Preview preview, string origin)
    {
        using var reader = new StreamReader(file.CreateReadStream());
        var html = await reader.ReadToEndAsync();
        return html
            .Replace(GenericTitle, $"{WebUtility.HtmlEncode(preview.Title)} — Agent 42", StringComparison.Ordinal)
            .Replace(GenericDescription, WebUtility.HtmlEncode(preview.Description), StringComparison.Ordinal)
            .Replace($"content=\"{ImagePath}\"", $"content=\"{origin}{ImagePath}\"", StringComparison.Ordinal);
    }
}
