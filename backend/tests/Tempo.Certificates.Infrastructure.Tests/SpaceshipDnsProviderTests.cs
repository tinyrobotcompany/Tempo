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

    private const string Put = """{"force":false,"items":[{"type":"A","name":"d-0123456789abcdef0123456789abcdef.tempo","address":"192.168.1.34","ttl":60}]}""";
    private const string DeleteOld = """[{"type":"A","name":"d-0123456789abcdef0123456789abcdef.tempo","address":"192.168.1.33"}]""";

    [Fact]
    [Trait("python", "test_service.py::test_dns_only_changes_exact_device_record")]
    public async Task A_new_address_is_put_before_the_previous_one_is_deleted()
    {
        api.Records.AddRange([
            FakeSpaceship.Record("@", "A", "203.0.113.1"),
            new JsonObject { ["name"] = "www", ["type"] = "CNAME", ["cname"] = "example.com" },
            FakeSpaceship.Record(Label, "A", "192.168.1.33"),
        ]);

        await Provider().SetAddressAsync(Hostname, "192.168.1.34", ["192.168.1.33"], Token);

        Assert.Equal(["PUT", "DELETE"], api.Methods);
        Assert.Equal([Put, DeleteOld], api.Calls.Select(call => call.Body));
        Assert.All(api.Calls, call => Assert.Equal(("key", "secret"), (call.Key, call.Secret)));
        Assert.Equal(
            ["@ A 203.0.113.1", "www CNAME ", Label + " A 192.168.1.34"],
            api.Records.Select(record => $"{record["name"]} {record["type"]} {record["address"]}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.34")]
    public async Task Without_another_published_address_only_the_new_record_is_put(string stale)
    {
        await Provider().SetAddressAsync(Hostname, "192.168.1.34", stale.Split(' ', StringSplitOptions.RemoveEmptyEntries), Token);

        Assert.Equal([Put], api.Calls.Select(call => call.Body));
    }

    [Fact]
    public async Task Every_stale_address_is_deleted_after_the_put()
    {
        api.Records.AddRange([FakeSpaceship.Record(Label, "A", "192.168.1.33"), FakeSpaceship.Record(Label, "A", "192.168.1.35")]);

        await Provider().SetAddressAsync(Hostname, "192.168.1.34", ["192.168.1.33", "192.168.1.34", "192.168.1.35"], Token);

        Assert.Equal(["PUT", "DELETE", "DELETE"], api.Methods);
        Assert.Equal([Label + " A 192.168.1.34"], api.Records.Select(record => $"{record["name"]} {record["type"]} {record["address"]}"));
    }

    [Fact]
    public async Task A_retry_after_a_completed_attempt_puts_again_and_finds_the_old_record_gone()
    {
        // The first attempt published .34 and deleted .33, then lost its checkpoint.
        api.Records.Add(FakeSpaceship.Record(Label, "A", "192.168.1.34"));

        await Provider().SetAddressAsync(Hostname, "192.168.1.34", ["192.168.1.33"], Token);

        Assert.Equal(["PUT", "DELETE"], api.Methods);
        Assert.Equal([Label + " A 192.168.1.34"], api.Records.Select(record => $"{record["name"]} {record["type"]} {record["address"]}"));
    }

    [Fact]
    public async Task A_failed_put_keeps_the_previous_record()
    {
        api.Status = HttpStatusCode.UnprocessableEntity;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().SetAddressAsync(Hostname, "192.168.1.34", ["192.168.1.33"], Token));

        Assert.Equal("dns_provider_error", failure.Message);
        Assert.Equal(["PUT"], api.Methods);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_failed_delete_is_a_provider_error(HttpStatusCode status)
    {
        api.DeleteStatus = status;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider().SetAddressAsync(Hostname, "192.168.1.34", ["192.168.1.33"], Token));

        Assert.Equal("dns_provider_error", failure.Message);
    }

    [Theory]
    [InlineData("8.8.8.8", "")]
    [InlineData("192.168.1.34", "192.168.1.33 8.8.8.8")]
    public async Task A_public_address_is_refused_before_any_call(string address, string stale)
    {
        await Assert.ThrowsAsync<Tempo.Certificates.Domain.RejectedRequestException>(() => Provider().SetAddressAsync(Hostname, address, stale.Split(' ', StringSplitOptions.RemoveEmptyEntries), Token));
        Assert.Empty(api.Calls);
    }

    [Theory]
    [InlineData("d-0123456789abcdef0123456789abcdef.waveform.tinyrobotcompany.io")]
    [InlineData("d-0123456789ABCDEF0123456789abcdef.tempo.tinyrobotcompany.io")]
    [InlineData("x.d-0123456789abcdef0123456789abcdef.tempo.tinyrobotcompany.io")]
    [Trait("python", "test_backend_guards.py::test_dns_cannot_mutate_another_product_namespace")]
    public async Task Names_outside_the_device_namespace_are_refused(string name)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().SetAddressAsync(name, "192.168.1.34", ["192.168.1.33"], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().PutChallengeAsync(name, new string('a', 43), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => Provider().RemoveChallengeAsync(name, new string('a', 43), Token));
        Assert.Empty(api.Calls);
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

    private static CancellationToken Token => TestContext.Current.CancellationToken;


    private SpaceshipDnsProvider Provider() =>
        (SpaceshipDnsProvider)new SpaceshipDnsProviderFactory(new HttpClient(api), Domain, Suffix)
            .Create(new DnsCredentials("key", "secret"), () => invalidated++);
}
