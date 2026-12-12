using System.Net;
using System.Text.Json.Nodes;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class SpaceshipDnsProviderTests
{
    private const string Domain = "tinyrobotcompany.io";
    private const string Suffix = "tempo.tinyrobotcompany.io";
    private const string Hostname = "d-0123456789abcdef0123456789abcdef." + Suffix;
    private const string Label = "d-0123456789abcdef0123456789abcdef.tempo";

    private readonly FakeSpaceship api = new();
    private int invalidated;

    [Fact]
    [Trait("python", "test_service.py::test_dns_only_changes_exact_device_record")]
    public async Task Only_the_devices_own_record_changes()
    {
        api.Records.AddRange([
            FakeSpaceship.Record("@", "A", "203.0.113.1"),
            new JsonObject { ["name"] = "www", ["type"] = "CNAME", ["cname"] = "example.com" },
            FakeSpaceship.Record(Label, "A", "192.168.1.33"),
        ]);

        await Provider().SetAddressAsync(Hostname, "192.168.1.34", Token);

        Assert.Equal(["GET", "PUT", "DELETE", "GET"], api.Methods);
        Assert.Equal("""{"force":false,"items":[{"type":"A","name":"d-0123456789abcdef0123456789abcdef.tempo","address":"192.168.1.34","ttl":60}]}""", api.Calls[1].Body);
        Assert.Equal("""[{"type":"A","name":"d-0123456789abcdef0123456789abcdef.tempo","address":"192.168.1.33"}]""", api.Calls[2].Body);
        Assert.All(api.Calls, call => Assert.Equal(("key", "secret"), (call.Key, call.Secret)));
        Assert.Equal(3, api.Records.Count);
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().SetAddressAsync("www." + Domain, "192.168.1.34", Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("python", "test_service.py::test_dns_existing_address_does_not_add_duplicate")]
    public async Task An_existing_address_is_not_added_twice(bool stale)
    {
        var desired = FakeSpaceship.Record(Label, "A", "192.168.1.34");
        var old = FakeSpaceship.Record(Label, "A", "192.168.1.33");
        api.Snapshots = new([stale ? [desired, old] : [desired], [desired.DeepClone().AsObject()]]);

        await Provider().SetAddressAsync(Hostname, "192.168.1.34", Token);

        Assert.Equal(stale ? ["DELETE"] : [], api.Mutations);
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.33")]
    [InlineData("192.168.1.34,192.168.1.34")]
    [InlineData("192.168.1.34,192.168.1.33")]
    [Trait("python", "test_service.py::test_dns_does_not_report_success_before_convergence")]
    public async Task Success_is_reported_only_after_convergence(string after)
    {
        var addresses = after.Split(',', StringSplitOptions.RemoveEmptyEntries);
        api.Snapshots = new([[], [.. addresses.Select(address => FakeSpaceship.Record(Label, "A", address))]]);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().SetAddressAsync(Hostname, "192.168.1.34", Token));
        Assert.Equal("dns_address_not_converged", failure.Message);
    }

    [Fact]
    public async Task Another_record_type_at_the_devices_name_is_a_conflict()
    {
        api.Records.Add(new JsonObject { ["name"] = Label, ["type"] = "CNAME", ["cname"] = "example.com" });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().SetAddressAsync(Hostname, "192.168.1.34", Token));
        Assert.Equal("dns_record_conflict", failure.Message);
        Assert.Empty(api.Mutations);
    }

    [Fact]
    public async Task A_public_address_is_refused_before_any_call() =>
        await Assert.ThrowsAsync<Tempo.Certificates.Domain.RejectedRequestException>(() => Provider().SetAddressAsync(Hostname, "8.8.8.8", Token));

    [Theory]
    [InlineData("d-0123456789abcdef0123456789abcdef.waveform.tinyrobotcompany.io")]
    [InlineData("d-0123456789ABCDEF0123456789abcdef.tempo.tinyrobotcompany.io")]
    [InlineData("x.d-0123456789abcdef0123456789abcdef.tempo.tinyrobotcompany.io")]
    [Trait("python", "test_backend_guards.py::test_dns_cannot_mutate_another_product_namespace")]
    public async Task Names_outside_the_device_namespace_are_refused(string name)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().SetAddressAsync(name, "192.168.1.34", Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().PutChallengeAsync(name, new string('a', 43), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().RemoveChallengeAsync(name, new string('a', 43), Token));
        Assert.Empty(api.Calls);
    }

    [Fact]
    [Trait("python", "test_backend_guards.py::test_dns_large_zone_lookup_uses_bounded_sorted_pages")]
    public async Task A_large_zone_is_searched_with_a_few_sorted_pages()
    {
        api.Records.AddRange(Enumerable.Range(0, 11000).Select(index => FakeSpaceship.Record($"a{index:000000}", "TXT")));
        api.Records.Add(FakeSpaceship.Record(Label, "A", "192.168.1.2"));
        api.Records.AddRange(Enumerable.Range(0, 11000).Select(index => FakeSpaceship.Record($"z{index:000000}", "TXT")));

        var records = await Provider().RecordsAsync(Label, Token);

        Assert.Equal(FakeSpaceship.Record(Label, "A", "192.168.1.2").ToJsonString(), Assert.Single(records).ToJsonString());
        Assert.True(api.Calls.Count < 12);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a000")]
    [InlineData("middle")]
    [InlineData("z999")]
    [InlineData("zzzz")]
    [Trait("python", "test_backend_guards.py::test_dns_sorted_lookup_handles_empty_missing_and_page_boundaries")]
    public async Task Lookups_handle_empty_zones_missing_names_and_page_boundaries(string label)
    {
        Assert.Empty(await Provider().RecordsAsync(label, Token));

        api.Records.AddRange(Enumerable.Range(0, 499).Select(index => FakeSpaceship.Record($"a{index:000}", "TXT")));
        api.Records.AddRange([FakeSpaceship.Record("middle", "TXT"), FakeSpaceship.Record("middle", "A")]);
        api.Records.AddRange(Enumerable.Range(0, 500).Select(index => FakeSpaceship.Record($"z{index:000}", "TXT")));

        var records = await Provider().RecordsAsync(label, Token);

        Assert.Equal(api.Records.Count(record => (string)record["name"]! == label), records.Count);
    }

    [Fact]
    [Trait("python", "test_backend_guards.py::test_dns_zone_size_change_fails_for_retry")]
    public async Task A_zone_that_changes_size_while_paging_fails_for_a_retry()
    {
        api.Pages = skip => Page(1000 + (skip > 0 ? 1 : 0), Enumerable.Range(skip, 500).Select(index => $"{index:0000}"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().RecordsAsync("0900", Token));
        Assert.Equal("dns_zone_changed_retry", failure.Message);
    }

    [Theory]
    [InlineData("unsorted")]
    [InlineData("short page")]
    [InlineData("negative total")]
    [InlineData("text total")]
    public async Task A_malformed_page_is_a_pagination_error(string fault)
    {
        api.Pages = _ => fault switch
        {
            "unsorted" => Page(2, ["b", "a"]),
            "short page" => Page(3, ["a", "b"]),
            "negative total" => Page(-1, []),
            _ => new JsonObject { ["total"] = "2", ["items"] = new JsonArray() },
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().RecordsAsync("a", Token));
        Assert.Equal("dns_pagination_error", failure.Message);
    }

    [Fact]
    public async Task A_record_set_spanning_more_than_eight_pages_is_refused()
    {
        api.Records.AddRange(Enumerable.Range(0, 4600).Select(_ => FakeSpaceship.Record("same", "TXT")));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().RecordsAsync("same", Token));
        Assert.Equal("dns_record_set_too_large", failure.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    [InlineData(HttpStatusCode.Forbidden, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, 0)]
    [InlineData(HttpStatusCode.InternalServerError, 0)]
    [Trait("python", "test_secret_cache.py::test_dns_authentication_failure_invalidates_without_replaying_mutation")]
    public async Task A_rejected_credential_is_invalidated_and_the_mutation_not_replayed(HttpStatusCode status, int expected)
    {
        api.Status = status;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().PutChallengeAsync(Hostname, new string('a', 43), Token));

        Assert.Equal("dns_provider_error", failure.Message);
        Assert.Single(api.Calls);
        Assert.Equal(expected, invalidated);
    }

    [Fact]
    public async Task Challenges_are_published_and_removed_at_the_acme_name()
    {
        var value = new string('a', 42) + "_";

        await Provider().PutChallengeAsync(Hostname, value, Token);
        await Provider().RemoveChallengeAsync(Hostname, value, Token);

        Assert.Equal("""{"force":false,"items":[{"type":"TXT","name":"_acme-challenge.d-0123456789abcdef0123456789abcdef.tempo","value":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa_","ttl":60}]}""", api.Calls[0].Body);
        Assert.Equal("""[{"type":"TXT","name":"_acme-challenge.d-0123456789abcdef0123456789abcdef.tempo","value":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa_"}]""", api.Calls[1].Body);
        Assert.Empty(api.Records);
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().PutChallengeAsync(Hostname, "short", Token));
    }

    [Fact]
    public void The_device_suffix_must_be_below_the_domain() =>
        Assert.Throws<ArgumentException>(() => new SpaceshipDnsProviderFactory(new HttpClient(api), "example.com", Suffix));

    [Fact]
    public void The_production_client_follows_no_redirects_ignores_proxies_and_needs_tls_1_2()
    {
        using var handler = SpaceshipDnsProviderFactory.CreateHandler();
        using var client = SpaceshipDnsProviderFactory.CreateHttpClient();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Equal(TimeSpan.FromSeconds(5), handler.ConnectTimeout);
        Assert.Equal(System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, handler.SslOptions.EnabledSslProtocols);
        Assert.Equal(TimeSpan.FromSeconds(15), client.Timeout);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject Page(int total, IEnumerable<string> names) => new()
    {
        ["total"] = total,
        ["items"] = new JsonArray([.. names.Select(name => (JsonNode)FakeSpaceship.Record(name, "TXT"))]),
    };

    private SpaceshipDnsProvider Provider() =>
        (SpaceshipDnsProvider)new SpaceshipDnsProviderFactory(new HttpClient(api), Domain, Suffix)
            .Create(new DnsCredentials("key", "secret"), () => invalidated++);
}
