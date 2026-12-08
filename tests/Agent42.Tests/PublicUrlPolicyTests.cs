using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>
/// The host pre-check that stays on when a user switches off the fetch allowlist (ADR 0164). It judges the URL's text only:
/// local names, private and non-canonical IP spellings, userinfo and a zone id are refused; ordinary public hosts pass.
/// </summary>
public sealed class PublicUrlPolicyTests
{
    [Theory]
    [InlineData("https://example.com/a?q=1")]
    [InlineData("http://news.example.org:8080/post")]
    [InlineData("https://93.184.216.34/")]
    [InlineData("https://[2606:2800:220:1:248:1893:25c8:1946]/")]
    [InlineData("https://sub.domain.co.uk/x#frag")]
    public void OptOut_AcceptsPublicUrls(string url) => Assert.True(PublicUrlPolicy.IsAcceptable(new Uri(url)));

    [Theory]
    [InlineData("http://localhost/")]
    [InlineData("http://localhost./")]
    [InlineData("http://LOCALHOST:5000/x")]
    [InlineData("http://app.localhost/")]
    [InlineData("http://db.internal/")]
    [InlineData("http://printer.local/")]
    [InlineData("http://nas.lan/")]
    [InlineData("http://x.home.arpa/")]
    [InlineData("http://intranet/")]
    [InlineData("http://10.0.0.5/")]
    [InlineData("http://172.16.4.1/")]
    [InlineData("http://192.168.1.1:8080/")]
    [InlineData("http://169.254.169.254/metadata/identity/oauth2/token")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://127.0.0.1:9000/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0x7f.1/")]
    [InlineData("http://0177.0.0.1/")]
    [InlineData("http://127.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://[::ffff:169.254.169.254]/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[fe80::1%25eth0]/")]
    [InlineData("http://[fd00::1]/")]
    [InlineData("http://[64:ff9b::a9fe:a9fe]/")]
    [InlineData("ftp://example.com/file")]
    [InlineData("file:///etc/passwd")]
    public void OptOut_StillRefusesNonPublicHosts(string url) => Assert.False(PublicUrlPolicy.IsAcceptable(new Uri(url)));

    [Theory]
    [InlineData("http://public.example.com@127.0.0.1/")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://user@example.com/")]
    public void OptOut_Userinfo_Refused(string url) => Assert.False(PublicUrlPolicy.IsAcceptable(new Uri(url)));
}
