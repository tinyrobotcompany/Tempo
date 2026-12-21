namespace Tempo.Certificates.Application.Tests;

public sealed class SecretCacheTests
{
    private readonly TestClock clock = new();

    [Fact]
    [Trait("python", "test_secret_cache.py::test_cache_expires_and_does_not_serve_stale_secrets_on_vault_failure")]
    public async Task A_secret_expires_after_its_lifetime_and_is_never_served_stale_on_failure()
    {
        var vault = new ScriptedSecretSource("old", new InvalidOperationException("unavailable"), "new");
        var cache = new SecretCache(vault, clock);

        Assert.Equal("old", await Get(cache, "spaceship-credentials"));
        clock.Advance(TimeSpan.FromSeconds(299));
        Assert.Equal("old", await Get(cache, "spaceship-credentials"));
        Assert.Single(vault.Reads);

        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Get(cache, "spaceship-credentials"));
        Assert.Equal("new", await Get(cache, "spaceship-credentials"));
        await Assert.ThrowsAsync<ArgumentException>(() => Get(cache, "arbitrary-key"));
        await Assert.ThrowsAsync<ArgumentException>(() => Get(cache, "acme-staging-roots"));
        Assert.Equal(3, vault.Reads.Count);
    }

    [Fact]
    public async Task Invalidate_forces_a_fresh_read_of_only_the_named_secrets()
    {
        var vault = new ScriptedSecretSource("key-1", "uri-1", "key-2");
        var cache = new SecretCache(vault, clock);
        await Get(cache, "acme-account-key");
        await Get(cache, "acme-account-uri-staging");

        cache.Invalidate("acme-account-key");

        Assert.Equal("key-2", await Get(cache, "acme-account-key"));
        Assert.Equal("uri-1", await Get(cache, "acme-account-uri-staging"));
    }

    [Theory]
    [InlineData("spaceship-credentials")]
    [InlineData("acme-account-key")]
    [InlineData("acme-account-uri-staging")]
    [InlineData("acme-account-uri-production")]
    [InlineData("acme-account-uri")]
    public async Task Only_the_worker_secrets_are_allowed(string name) =>
        Assert.Equal("value", await Get(new SecretCache(new ScriptedSecretSource("value"), clock), name));

    [Theory]
    [InlineData(0)]
    [InlineData(301)]
    public void The_lifetime_is_positive_and_at_most_five_minutes(int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SecretCache(new ScriptedSecretSource(), clock, TimeSpan.FromSeconds(seconds)));

    private static Task<string> Get(SecretCache cache, string name) =>
        cache.GetSecretAsync(name, TestContext.Current.CancellationToken);
}
