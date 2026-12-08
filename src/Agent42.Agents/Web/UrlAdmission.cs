namespace Agent42.Agents;

/// <summary>Why <see cref="FetchableUrlList.Admit"/> accepted or refused a URL (ADR 0164), so a tool can word its refusal and log the admission.</summary>
public enum UrlAdmission
{
    /// <summary>The exact (normalized) URL is on a list: a search result, the user's own, or a seeding MCP server's.</summary>
    OnList,

    /// <summary>Not on a list, admitted because this run's user switched off the allowlist and the host pre-check passed.</summary>
    AnyPublicUrl,

    /// <summary>Not on a list, and the allowlist is on for this run (the default).</summary>
    NotOnList,

    /// <summary>The allowlist is off for this run, but the host pre-check refused the URL (a local or private-looking address).</summary>
    NotPublicHost,
}
