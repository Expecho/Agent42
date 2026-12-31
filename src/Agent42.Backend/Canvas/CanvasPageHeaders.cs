namespace Agent42.Backend;

/// <summary>
/// Response headers for the owner's canvas and office pages (ADR 0168, 0185). <c>/canvas/</c> has a one-click consequential action (answering a
/// question an outside agent asked), so another origin must not be able to frame it and steal the click: <c>frame-ancestors 'self'</c>.
/// <c>/office/</c> deletes logbook entries, so the same holds there. Scoped to those two, so the public share viewer (<c>/shared/canvas.html</c>), <c>/fleet/</c> and everything else are untouched.
/// The sandboxed html widget frames are served from an API route, not from this page, so they are unaffected.
/// </summary>
public static class CanvasPageHeaders
{
    /// <summary>The header value.</summary>
    public const string FrameAncestors = "frame-ancestors 'self'";

    /// <summary>Call BEFORE <c>UseDefaultFiles</c>/<c>UseStaticFiles</c> in every host that serves <c>wwwroot</c>.</summary>
    public static IApplicationBuilder UseCanvasPageHeaders(this IApplicationBuilder app)
        => app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/canvas", StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.StartsWithSegments("/office", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.ContentSecurityPolicy = FrameAncestors;
            }

            return next(context);
        });
}
