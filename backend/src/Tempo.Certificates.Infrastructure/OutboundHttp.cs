using System.Security.Authentication;

namespace Tempo.Certificates.Infrastructure;

/// <summary>The HTTP client for Spaceship and the CA, as the Python sessions: TLS 1.2 or later,
/// no proxy from the environment, no redirects, 5 s to connect and 15 s per request.</summary>
public static class OutboundHttp
{
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
    };

    public static HttpClient CreateClient() => new(CreateHandler()) { Timeout = TimeSpan.FromSeconds(15) };
}
