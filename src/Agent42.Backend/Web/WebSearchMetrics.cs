using System.Diagnostics.Metrics;

namespace Agent42.Backend;

/// <summary>
/// The hosted web-search vendors' spend (ADR 0170), on the app's own meter so the existing OpenTelemetry setup exports it.
/// Credits are an <b>estimate</b> from checked-in per-vendor rules (no vendor call, no response field parsed), and a request the
/// vendor may bill but we do not count (non-2xx, timeout, unreadable page) makes the figure an under-count. Tags are three fixed
/// vocabularies only: never a query, URL, key, key hash or user id.
/// </summary>
public static class WebSearchMetrics
{
    /// <summary>Values of the <c>operation</c> tag.</summary>
    public static class Operations
    {
        public const string Search = "search";
        public const string Read = "read";
    }

    /// <summary>Values of the <c>key</c> tag.</summary>
    public static class Keys
    {
        public const string Operator = "operator";
        public const string User = "user";
    }

    public const string CreditsName = "websearch.credits";
    public const string RequestsName = "websearch.requests";
    public const string ExhaustedName = "websearch.exhausted";

    private static readonly Meter Meter = new(LiveTelemetryCaptureExtensions.OtelSourceName);

    private static readonly Counter<double> Credits =
        Meter.CreateCounter<double>(CreditsName, unit: "{credit}", description: "Estimated vendor credits consumed by hosted web search and page reads (checked-in rules; an under-count when the vendor bills a request we do not count). Exa bills in dollars and is not counted here.");

    private static readonly Counter<long> Requests =
        Meter.CreateCounter<long>(RequestsName, unit: "{request}", description: "Billable hosted web-search requests: a vendor 2xx that produced our result.");

    private static readonly Counter<long> ExhaustedCounter =
        Meter.CreateCounter<long>(ExhaustedName, unit: "{failure}", description: "Hosted web-search requests the vendor refused because the key is out of credits (Tavily 432/433, Firecrawl and Exa 402).");

    /// <summary>One billable request; <paramref name="credits"/> of 0 means the vendor has no credit rule, so only the request is counted.</summary>
    public static void Consumed(string provider, string operation, bool perUserKey, double credits)
    {
        var tags = Tags(provider, operation, perUserKey);
        Requests.Add(1, tags);
        if (credits > 0)
        {
            Credits.Add(credits, tags);
        }
    }

    /// <summary>One request the vendor refused as out of credits.</summary>
    public static void Exhausted(string provider, string operation, bool perUserKey) =>
        ExhaustedCounter.Add(1, Tags(provider, operation, perUserKey));

    private static KeyValuePair<string, object?>[] Tags(string provider, string operation, bool perUserKey) =>
    [
        new("provider", provider),
        new("operation", operation),
        new("key", perUserKey ? Keys.User : Keys.Operator),
    ];
}
