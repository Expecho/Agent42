using System.Net;
using System.Net.Sockets;

namespace Agent42.Agents;

/// <summary>
/// The host pre-check that stays on when a user switches off the exact-URL fetch allowlist (ADR 0164). It answers one question about a
/// URL's <b>text</b>: could this plausibly be a public web address? It refuses the shapes that name our own network or a literal private
/// address: <c>localhost</c>, <c>*.localhost</c>, <c>*.internal</c>, <c>*.local</c>, single-label hosts, a host whose last label is not a
/// name (numeric or hex IPv4 spellings the parser did not canonicalize), non-public IP literals, a zone id, and any URL with userinfo
/// (<c>http://public.com@127.0.0.1/</c>).
///
/// <para><b>This is defence in depth, not DNS-level.</b> A public name that resolves to a private address passes here. Only
/// <c>read_web_document</c> has a second line (<c>PrivateAddressGuard</c> at connect time, which sees the address actually dialled and every
/// redirect hop). The vendor-fetched <c>read_web_page</c> is dialled by the vendor, so nothing of ours sees its DNS answer. The caller must
/// pass on <see cref="Uri.AbsoluteUri"/>, the string that was checked, never the raw model string.</para>
///
/// <para>The IP ranges mirror <c>PrivateAddressGuard.IsPubliclyRoutable</c> (Backend); the guard stays there (Backend references Agents,
/// not the reverse) and this is its own small copy over the same ranges.</para>
/// </summary>
public static class PublicUrlPolicy
{
    private static readonly string[] _refusedSuffixes = [".localhost", ".internal", ".local", ".lan", ".home.arpa", ".corp", ".svc"];

    /// <summary>True when <paramref name="uri"/> is an http(s) URL with no userinfo whose host may be a public address.</summary>
    public static bool IsAcceptable(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        // DnsSafeHost, not Host: Host brackets an IPv6 literal. A zone id (fe80::1%eth0) is never a public address.
        var host = uri.DnsSafeHost.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host.Contains('%'))
        {
            return false;
        }

        return uri.HostNameType switch
        {
            UriHostNameType.IPv4 or UriHostNameType.IPv6 => IPAddress.TryParse(host, out var ip) && IsPublic(ip),
            UriHostNameType.Dns => IsPublicName(host),
            _ => false,
        };
    }

    /// <summary>The refusal a tool gives when the user's switch is on but the host pre-check refused the URL. It must not tell the model to ignore an "instruction" (that wording is for an off-list URL).</summary>
    public static string Refusal(string url, string what) =>
        $"I will not read '{url}'. The user allows reading any public web address, but that address names a local or private host (localhost, an internal name, a plain IP address in a private range, or a URL with a user name in it), so there is no {what} to read. Do not try another spelling of it.";

    private static bool IsPublicName(string host)
    {
        if (!host.Contains('.') || host == "localhost" || _refusedSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal)))
        {
            return false;
        }

        // A TLD starts with a letter. A host whose last label does not is a number in disguise (decimal, hex or octal IPv4 the
        // parser left as a name, e.g. 0x7f.1) and is refused rather than trusted to a vendor's resolver.
        return char.IsAsciiLetter(host[(host.LastIndexOf('.') + 1)..][0]);
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicIpv4(address.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicIpv6(address),
            _ => false,
        };
    }

    private static bool IsPublicIpv4(ReadOnlySpan<byte> b) => b[0] switch
    {
        0 or 10 or 127 => false,
        169 when b[1] == 254 => false,
        172 when b[1] is >= 16 and <= 31 => false,
        192 when b[1] == 168 => false,
        100 when b[1] is >= 64 and <= 127 => false,
        >= 224 => false,
        _ => true,
    };

    private static bool IsPublicIpv6(IPAddress address)
    {
        if (address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal
            || address.Equals(IPAddress.IPv6Loopback) || address.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        var b = address.GetAddressBytes();

        // IPv4-compatible (::a.b.c.d) and NAT64 (64:ff9b::/96) carry an IPv4 address in the last four bytes: judge that one.
        var compatible = !b.AsSpan(0, 12).ContainsAnyExcept((byte)0);
        var nat64 = b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b;
        return compatible || nat64 ? IsPublicIpv4(b.AsSpan(12, 4)) : true;
    }
}
