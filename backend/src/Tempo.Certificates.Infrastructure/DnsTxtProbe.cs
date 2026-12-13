using DnsClient;

namespace Tempo.Certificates.Infrastructure;

/// <summary>Resolves TXT records without a cache, 5 s per query, as issuer.py's resolver loop.</summary>
public sealed class DnsTxtProbe(ILookupClient client) : ITxtProbe
{
    public static ILookupClient CreateClient(params System.Net.IPEndPoint[] servers)
    {
        var options = servers.Length == 0 ? new LookupClientOptions() : new LookupClientOptions(servers);
        options.UseCache = false;
        options.Timeout = TimeSpan.FromSeconds(5);
        options.Retries = 0;
        options.ThrowDnsErrors = false;
        return new LookupClient(options);
    }

    public async Task<bool> HasValueAsync(string name, string value, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.QueryAsync(name, QueryType.TXT, QueryClass.IN, cancellationToken).ConfigureAwait(false);
            return response.Answers.TxtRecords().Any(record => string.Concat(record.Text) == value);
        }
        catch (DnsResponseException)
        {
            // Like dns.exception.DNSException in Python: not visible yet, try again.
            return false;
        }
    }
}
