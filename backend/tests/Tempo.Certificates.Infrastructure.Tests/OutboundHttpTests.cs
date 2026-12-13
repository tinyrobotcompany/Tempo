using System.Security.Authentication;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class OutboundHttpTests
{
    [Fact]
    public void The_client_follows_no_redirects_ignores_proxies_and_needs_tls_1_2()
    {
        using var handler = OutboundHttp.CreateHandler();
        using var client = OutboundHttp.CreateClient();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Equal(TimeSpan.FromSeconds(5), handler.ConnectTimeout);
        Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
        Assert.Equal(TimeSpan.FromSeconds(15), client.Timeout);
    }
}
