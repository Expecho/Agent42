using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Agent42.Agents;

/// <summary>A message in a thread listing (<c>read_thread</c>): no labels.</summary>
public sealed record GmailThreadMessage(string Id, string From, string Date, string Body);

/// <summary>A single message (<c>read_email</c>); <see cref="Labels"/> tell the user's own mail (<c>SENT</c>, <c>DRAFT</c>) apart.</summary>
public sealed record GmailMessage(
    string Id, string ThreadId, string From, string Subject, string Date, string Body, IReadOnlyList<string> Labels);

/// <summary>A <c>search_email</c> hit.</summary>
public sealed record GmailSearchHit(string Id, string ThreadId, string From, string Subject, string Snippet, string Date);

/// <summary>A parsed Gmail tool result: the value, or a failure whose text is what the user/log can read.</summary>
public sealed record GmailResult<T>(T? Value, string? Failure)
{
    public bool Ok => Failure is null;

    public static GmailResult<T> Success(T value) => new(value, null);

    public static GmailResult<T> Fail(string failure) => new(default, failure);
}

/// <summary>
/// Parses the four JSON shapes of the Gmail MCP server (sibling repo <c>Expecho/mcpserver</c>, <c>GmailJson</c>) as a
/// tool call returns them in-process (ADR 0162). A call yields what <see cref="McpToolResultShaper"/>-wrapped tools
/// yield: a <see cref="string"/>, a <see cref="TextContent"/> or a <see cref="JsonElement"/>. A <c>{"notice": "..."}</c>
/// object (an error, or the server's replacement for a result over 8192 characters), malformed JSON or a missing field
/// is a typed failure, never an exception: a watch counts it and moves on.
/// </summary>
public static class GmailToolResults
{
    public static GmailResult<IReadOnlyList<GmailThreadMessage>> ParseThread(object? raw)
        => Parse(raw, "thread", root =>
        {
            var messages = root.GetProperty("messages").EnumerateArray()
                .Select(m => new GmailThreadMessage(Str(m, "id"), Str(m, "from"), Str(m, "date"), Str(m, "body")))
                .Where(m => m.Id.Length > 0)
                .ToList();
            return (IReadOnlyList<GmailThreadMessage>)messages;
        });

    public static GmailResult<GmailMessage> ParseEmail(object? raw)
        => Parse(raw, "message", m =>
        {
            var id = Str(m, "id");
            if (id.Length == 0)
            {
                throw new JsonException("message has no id");
            }

            var labels = m.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array
                ? l.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                : [];
            return new GmailMessage(id, Str(m, "threadId"), Str(m, "from"), Str(m, "subject"), Str(m, "date"), Str(m, "body"), labels);
        });

    public static GmailResult<IReadOnlyList<GmailSearchHit>> ParseSearch(object? raw)
        => Parse(raw, null, root =>
        {
            var hits = root.GetProperty("messages").EnumerateArray()
                .Select(m => new GmailSearchHit(
                    Str(m, "id"), Str(m, "threadId"), Str(m, "from"), Str(m, "subject"), Str(m, "snippet"), Str(m, "date")))
                .Where(h => h.Id.Length > 0)
                .ToList();
            return (IReadOnlyList<GmailSearchHit>)hits;
        });

    /// <summary>The text of a tool result, or null when it has none.</summary>
    public static string? ToText(object? raw) => raw switch
    {
        null => null,
        string s => s,
        TextContent t => t.Text,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement e => e.GetRawText(),
        _ => raw.ToString(),
    };

    private static GmailResult<T> Parse<T>(object? raw, string? wrapper, Func<JsonElement, T> read)
    {
        var text = ToText(raw);
        if (string.IsNullOrWhiteSpace(text))
        {
            return GmailResult<T>.Fail("The Gmail tool returned nothing.");
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return GmailResult<T>.Fail("The Gmail tool returned an unexpected result.");
            }

            if (root.TryGetProperty("notice", out var notice))
            {
                return GmailResult<T>.Fail(notice.ValueKind == JsonValueKind.String ? notice.GetString()! : notice.GetRawText());
            }

            var body = wrapper is null ? root : root.GetProperty(wrapper);
            return GmailResult<T>.Success(read(body));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return GmailResult<T>.Fail("The Gmail tool returned a result that could not be read.");
        }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
