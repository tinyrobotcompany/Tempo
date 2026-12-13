using System.Net;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure;

/// <summary>Creates a <see cref="SpaceshipDnsProvider"/> per worker cycle, sharing one HTTP client.</summary>
public sealed class SpaceshipDnsProviderFactory : IDnsProviderFactory
{
    private readonly HttpClient http;
    private readonly string domain;
    private readonly string suffix;

    public SpaceshipDnsProviderFactory(HttpClient http, string domain, string suffix)
    {
        if (!suffix.EndsWith("." + domain, StringComparison.Ordinal))
        {
            throw new ArgumentException("The device suffix must be below the DNS domain.", nameof(suffix));
        }

        this.http = http;
        this.domain = domain;
        this.suffix = suffix;
    }

    /// <summary>As dns.py's session: TLS 1.2 or later, no proxy from the environment, no redirects, a 5 s connect timeout.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
    };

    /// <summary>The production client: <see cref="CreateHandler"/> and a 15 s limit per request.</summary>
    public static HttpClient CreateHttpClient() => new(CreateHandler()) { Timeout = TimeSpan.FromSeconds(15) };

    public IDnsProvider Create(DnsCredentials credentials, Action authenticationFailed) =>
        new SpaceshipDnsProvider(http, domain, suffix, credentials, authenticationFailed);
}

/// <summary>
/// Port of dns.py <c>Spaceship</c>. Every mutation is limited to one device's
/// own name below the device suffix. Provider responses are never logged or
/// put in exception messages, as they may contain account data.
/// </summary>
public sealed partial class SpaceshipDnsProvider(
    HttpClient http,
    string domain,
    string suffix,
    DnsCredentials credentials,
    Action authenticationFailed) : IDnsProvider
{
    private const int PageSize = 500;
    private const int MaxRecordPages = 8;

    private readonly Uri endpoint = new("https://spaceship.dev/api/v1/dns/records/" + domain);

    public async Task SetAddressAsync(string hostname, string address, CancellationToken cancellationToken)
    {
        var label = Label(hostname);
        address = LanAddress.Validate(address);
        var records = await RecordsAsync(label, cancellationToken).ConfigureAwait(false);
        if (records.Any(record => Type(record) is not ("A" or "TXT")))
        {
            throw new InvalidOperationException("dns_record_conflict");
        }

        // Add before deleting, so a failed provider call keeps the old endpoint.
        if (!records.Any(record => Type(record) == "A" && Address(record) == address))
        {
            await CallAsync(HttpMethod.Put, Put(new JsonObject { ["type"] = "A", ["name"] = label, ["address"] = address, ["ttl"] = 60 }), cancellationToken).ConfigureAwait(false);
        }

        var old = records.Where(record => Type(record) == "A" && Address(record) != address)
            .Select(record => (JsonNode)new JsonObject { ["type"] = "A", ["name"] = label, ["address"] = Address(record) })
            .ToArray();
        if (old.Length > 0)
        {
            await CallAsync(HttpMethod.Delete, new JsonArray(old), cancellationToken).ConfigureAwait(false);
        }

        var current = await RecordsAsync(label, cancellationToken).ConfigureAwait(false);
        if (current.Any(record => Type(record) is not ("A" or "TXT"))
            || !current.Where(record => Type(record) == "A").Select(Address).SequenceEqual([address]))
        {
            throw new InvalidOperationException("dns_address_not_converged");
        }
    }

    public Task PutChallengeAsync(string hostname, string value, CancellationToken cancellationToken)
    {
        var label = "_acme-challenge." + Label(hostname);
        if (!ChallengeValue().IsMatch(value))
        {
            throw new ArgumentException("Invalid DNS-01 value.", nameof(value));
        }

        return CallAsync(HttpMethod.Put, Put(new JsonObject { ["type"] = "TXT", ["name"] = label, ["value"] = value, ["ttl"] = 60 }), cancellationToken);
    }

    public Task RemoveChallengeAsync(string hostname, string value, CancellationToken cancellationToken)
    {
        var label = "_acme-challenge." + Label(hostname);
        return CallAsync(HttpMethod.Delete, new JsonArray(new JsonObject { ["type"] = "TXT", ["name"] = label, ["value"] = value }), cancellationToken);
    }

    /// <summary>
    /// The records named <paramref name="label"/>. Spaceship orders by name but has
    /// no exact-name query, so this binary-searches sorted pages instead of
    /// downloading the whole zone, and fails if the zone changes size meanwhile.
    /// </summary>
    internal async Task<List<JsonObject>> RecordsAsync(string label, CancellationToken cancellationToken)
    {
        var pages = new Dictionary<int, List<JsonObject>>();
        long? total = null;

        async Task<List<JsonObject>> Page(int index)
        {
            if (pages.TryGetValue(index, out var cached))
            {
                return cached;
            }

            var reply = await CallAsync(HttpMethod.Get, null, cancellationToken, $"?take={PageSize}&skip={index * PageSize}&orderBy=name").ConfigureAwait(false);
            if (reply?["total"] is not JsonValue count || !count.TryGetValue<long>(out var size) || size is < 0 or > int.MaxValue
                || reply["items"] is not JsonArray items)
            {
                throw new InvalidOperationException("dns_pagination_error");
            }

            if (total is not null && size != total)
            {
                throw new InvalidOperationException("dns_zone_changed_retry");
            }

            total = size;
            var records = items.Select(item => item as JsonObject ?? throw new InvalidOperationException("dns_pagination_error")).ToList();
            var names = records.Select(Name).ToList();
            if (!names.SequenceEqual(names.Order(StringComparer.Ordinal)) || records.Count != Math.Min(PageSize, Math.Max(0, size - ((long)index * PageSize))))
            {
                throw new InvalidOperationException("dns_pagination_error");
            }

            pages[index] = records;
            return records;
        }

        await Page(0).ConfigureAwait(false);
        var pageCount = (int)((total!.Value + PageSize - 1) / PageSize);
        label = label.ToLowerInvariant();
        int low = 0, high = pageCount;
        while (low < high)
        {
            var middle = (low + high) / 2;
            var items = await Page(middle).ConfigureAwait(false);
            if (string.CompareOrdinal(Name(items[^1]), label) < 0)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        var found = new List<JsonObject>();
        // Bound pathological duplicate sets without imposing a fleet-size ceiling.
        for (var index = low; index < Math.Min(pageCount, low + MaxRecordPages); index++)
        {
            var items = await Page(index).ConfigureAwait(false);
            found.AddRange(items.Where(record => Name(record) == label));
            if (string.CompareOrdinal(Name(items[^1]), label) > 0 || index == pageCount - 1)
            {
                return found;
            }
        }

        return low == pageCount ? found : throw new InvalidOperationException("dns_record_set_too_large");
    }

    private string Label(string hostname)
    {
        if (!DeviceName().IsMatch(hostname) || !hostname.EndsWith("." + suffix, StringComparison.Ordinal)
            || hostname.Length != "d-".Length + 32 + 1 + suffix.Length)
        {
            throw new ArgumentException("DNS mutation outside the device namespace.", nameof(hostname));
        }

        return hostname[..^(domain.Length + 1)];
    }

    private async Task<JsonObject?> CallAsync(HttpMethod method, JsonNode? body, CancellationToken cancellationToken, string query = "")
    {
        using var request = new HttpRequestMessage(method, endpoint + query);
        request.Headers.Add("X-API-Key", credentials.Key);
        request.Headers.Add("X-API-Secret", credentials.Secret);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            authenticationFailed();
        }

        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent))
        {
            throw new InvalidOperationException("dns_provider_error");
        }

        return response.StatusCode == HttpStatusCode.OK
            ? JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject
            : null;
    }

    private static JsonObject Put(JsonObject item) => new() { ["force"] = false, ["items"] = new JsonArray(item) };

    private static string Name(JsonObject record) => ((string?)record["name"] ?? "").ToLowerInvariant();

    private static string? Type(JsonObject record) => (string?)record["type"];

    private static string? Address(JsonObject record) => (string?)record["address"];

    [GeneratedRegex(@"\Ad-[0-9a-f]{32}\.", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeValue();
}
