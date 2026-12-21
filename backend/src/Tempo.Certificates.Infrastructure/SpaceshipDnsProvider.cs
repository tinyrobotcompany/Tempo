using System.Net;
using System.Net.Http.Json;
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
    private readonly Uri endpoint = new("https://spaceship.dev/api/v1/dns/records/" + domain);

    /// <summary>
    /// Adds the new A record, then deletes each stale one. Spaceship has no
    /// exact-name query and its name order is not ordinal, so the zone is never
    /// listed: which addresses this service may have published is the worker's own state.
    /// </summary>
    public async Task SetAddressAsync(string hostname, string address, IReadOnlyCollection<string> stale, CancellationToken cancellationToken)
    {
        var label = Label(hostname);
        address = LanAddress.Validate(address);
        var old = stale.Select(LanAddress.Validate).Where(previous => previous != address).Distinct().ToList();

        // Add before deleting, so a failed provider call keeps the old endpoint.
        await CallAsync(HttpMethod.Put, Put(new JsonObject { ["type"] = "A", ["name"] = label, ["address"] = address, ["ttl"] = 60 }), cancellationToken).ConfigureAwait(false);
        foreach (var previous in old)
        {
            // 404 means already deleted (an earlier attempt, or never published): the PUT
            // just succeeded on this endpoint, so the domain and route exist.
            await CallAsync(HttpMethod.Delete, new JsonArray(new JsonObject { ["type"] = "A", ["name"] = label, ["address"] = previous }), cancellationToken, goneIsDone: true).ConfigureAwait(false);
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

    private string Label(string hostname)
    {
        if (!DeviceName().IsMatch(hostname) || !hostname.EndsWith("." + suffix, StringComparison.Ordinal)
            || hostname.Length != "d-".Length + 32 + 1 + suffix.Length)
        {
            throw new ArgumentException("DNS mutation outside the device namespace.", nameof(hostname));
        }

        return hostname[..^(domain.Length + 1)];
    }

    private async Task CallAsync(HttpMethod method, JsonNode body, CancellationToken cancellationToken, bool goneIsDone = false)
    {
        using var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Add("X-API-Key", credentials.Key);
        request.Headers.Add("X-API-Secret", credentials.Secret);
        request.Content = JsonContent.Create(body);

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            authenticationFailed();
        }

        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent)
            && !(goneIsDone && response.StatusCode == HttpStatusCode.NotFound))
        {
            throw new InvalidOperationException("dns_provider_error");
        }
    }

    private static JsonObject Put(JsonObject item) => new() { ["force"] = false, ["items"] = new JsonArray(item) };


    [GeneratedRegex(@"\Ad-[0-9a-f]{32}\.", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeValue();
}
