using System.Text;


namespace Agent42.Backend;

/// <summary>
/// The public canvas agent guide route (ADR 0166 amendment: agent guide). <c>/shared/*</c> is already an Easy Auth excluded path and a
/// <see cref="PublicPaths"/> entry, so this adds no exclusion and no Bicep change; the route is public, so it serves ONE embedded
/// document, takes no input, never calls <c>GetUserId()</c> and carries no tenant value. It has no DI parameters on purpose: every
/// <c>MapAgentApi</c> host maps it (gotchas: route matcher).
/// </summary>
public static partial class AgentApi
{
    private static void MapCanvasGuideEndpoints(IEndpointRouteBuilder app)
        => app.MapMethods(CanvasAgentGuide.Path, ["GET", "HEAD"], ServeCanvasGuide);

    private static IResult ServeCanvasGuide(HttpContext http)
    {
        http.Response.Headers.CacheControl = "public, max-age=300";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Text(CanvasAgentGuide.Content, "text/markdown; charset=utf-8", Encoding.UTF8);
    }
}
