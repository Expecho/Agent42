using System.Net;

namespace Agent42.DevHost;

/// <summary>
/// Answers every Google Static Maps request with a tiny PNG (ADR 0167), so the offline host and the e2e spec draw map widgets without a
/// real key and without any request leaving the machine. The URL it received is deliberately ignored.
/// </summary>
internal sealed class FakeStaticMapsHandler : HttpMessageHandler
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) };
        response.Content.Headers.ContentType = new("image/png");
        return Task.FromResult(response);
    }
}
