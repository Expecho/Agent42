namespace Agent42.Backend;

/// <summary>
/// Response headers for the owner's canvas page (ADR 0168). <c>/canvas/</c> now has a one-click consequential action (answering a
/// question an outside agent asked), so another origin must not be able to frame it and steal the click: <c>frame-ancestors 'self'</c>.
/// Scoped to <c>/canvas</c> only, so the public share viewer (<c>/shared/canvas.html</c>), <c>/fleet/</c> and everything else are untouched.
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
            if (context.Request.Path.StartsWithSegments("/canvas", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.ContentSecurityPolicy = FrameAncestors;
            }

            return next(context);
        });
}
