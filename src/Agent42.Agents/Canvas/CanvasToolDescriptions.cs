namespace Agent42.Agents;

/// <summary>
/// The tool descriptions for the Canvas MCP tools, as constants so the MCP surface and the chat tool share one
/// source. The description IS the schema the model reads (rule 11), so each widget kind carries one JSON example.
/// </summary>
public static class CanvasToolDescriptions
{
    /// <summary>The Canvas MCP tool names.</summary>
    public const string ListName = "canvas_list";

    /// <inheritdoc cref="ListName"/>
    public const string GetName = "canvas_get";

    /// <inheritdoc cref="ListName"/>
    public const string CreateName = "canvas_create";

    /// <inheritdoc cref="ListName"/>
    public const string AddWidgetName = "canvas_add_widget";

    /// <inheritdoc cref="ListName"/>
    public const string UpdateWidgetName = "canvas_update_widget";

    /// <inheritdoc cref="ListName"/>
    public const string RemoveWidgetName = "canvas_remove_widget";

    /// <summary>Lists the owner's canvases.</summary>
    public const string CanvasList =
        "List the canvases of the user this key belongs to. Returns canvasId, title, widget count and revision for each. " +
        "Call this first to find the canvasId to work in.";

    /// <summary>Reads one canvas with its widgets.</summary>
    public const string CanvasGet =
        "Read one canvas: its title and every widget (widgetId, kind, title, author, position x/y/w/h on a 12-column grid, " +
        "revision and content). Read before updating a widget so you change the current content, not a guess.";

    /// <summary>Creates a canvas.</summary>
    public const string CanvasCreate =
        "Create a new empty canvas and return its canvasId. Title is at most 100 characters. " +
        "A user may hold a limited number of canvases; over the limit the call is refused.";

    /// <summary>Adds a widget. Carries one JSON example per kind.</summary>
    public const string CanvasAddWidget =
        "Add one widget to a canvas and return its widgetId. The author is taken from the API key you call with, never from an argument. " +
        "Position (x, y) and size (w, h, in 12-column grid units) are optional: omit them and the widget is auto-placed without overlap. " +
        "Content over the limit is REFUSED, never truncated (64 KB in general; text 8 KB; diagram 20 KB; table at most 200 rows x 20 columns, " +
        "cells at most 500 characters; chart at most 5000 data points; title at most 100 characters). " +
        "A canvas holds at most 100 widgets. kind is one of markdown, text, status, url, table, chart, diagram, image, html, " +
        "and content is a string whose shape depends on kind. Examples of content, one per kind: " +
        "markdown: \"# Heading\\n- item\" (GitHub-flavoured markdown, sanitised). " +
        "text: \"A short plain note.\" (plain text, 8 KB). " +
        "status: {\"state\":\"ok\",\"label\":\"Build\",\"detail\":\"passed in 2m\"} (state is ok, warn, error, info or unknown; label required; detail optional). " +
        "url: \"https://example.com/report\" (one http or https URL; javascript:, data: and file: are refused). " +
        "table: {\"columns\":[\"Name\",\"Count\"],\"rows\":[[\"apples\",3],[\"pears\",5]]} (every row has one cell per column; cells are strings, numbers, booleans or null). " +
        "chart: {\"type\":\"bar\",\"data\":{\"labels\":[\"Mon\",\"Tue\"],\"datasets\":[{\"label\":\"Visits\",\"data\":[12,19]}]}} (a plain-JSON Chart.js config: no functions, no callbacks). " +
        "diagram: \"flowchart TD\\n  A[Start] --> B[Done]\" (Mermaid source, 20 KB). " +
        "image: {\"url\":\"https://example.com/photo.png\"} (an https URL; http and data: are refused). To upload an image instead, leave content out and pass the file as the " +
        "imageBase64 argument, e.g. imageBase64: \"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==\" " +
        "(PNG, JPEG, GIF or WebP only, checked by its bytes; at most 1 MB; SVG is refused; counts toward the canvas's 4 MB total). " +
        "html: \"<h1>Hi</h1><script>/* ... */</script>\" (a full page; it runs in a sandbox with scripts allowed but NO network access and no access to the page around it, so it must be self-contained).";

    /// <summary>Updates a widget.</summary>
    public const string CanvasUpdateWidget =
        "Replace the content (and optionally the title, position or size) of an existing widget. Send the COMPLETE new content, not a diff. " +
        "The content shape per kind is the same as canvas_add_widget and is validated the same way; over-limit content is refused and the old content stays. For an image widget, send a replacement file as imageBase64 instead of content. " +
        "The widget keeps its original author; the key you call with is not recorded as a new author. Omit x, y, w, h to keep the current placement.";

    /// <summary>Removes a widget.</summary>
    public const string CanvasRemoveWidget =
        "Remove one widget from a canvas by widgetId. This cannot be undone. Read the canvas first if you are unsure which widgetId to remove.";
}
