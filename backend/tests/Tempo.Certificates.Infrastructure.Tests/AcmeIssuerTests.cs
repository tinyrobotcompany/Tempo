using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;
using static Tempo.Certificates.Infrastructure.Tests.TestCertificates;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class AcmeIssuerTests
{
    private const string Staging = "https://acme-staging-v02.api.letsencrypt.org";

    // The stored acme-account-key format: PKCS#8 RSA-3072 (spike check 1).
    private static readonly RSA AccountKey = RSA.Create(3072);

    private readonly FakeAcme acme = new(AccountKey, Staging);
    private readonly ECDsa deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly X509Certificate2 root = Root();
    private readonly List<string> events = [];
    private readonly SteppingTime time = new(Now);
    private Func<int, bool> propagated = attempt => attempt >= 2;
    private readonly string csr;

    public AcmeIssuerTests()
    {
        var intermediate = Intermediate(root);
        acme.Chain = Pem(Leaf(intermediate, deviceKey), intermediate);
        csr = Csr(deviceKey);
    }

    [Fact]
    [Trait("python", "issuer.py::AcmeIssuer.issue")]
    public async Task A_certificate_is_issued_with_the_checkpoint_first_and_the_charge_just_before_finalize()
    {
        var issued = await Issue();

        var value = Assert.Single(events, entry => entry.StartsWith("record ", StringComparison.Ordinal))["record ".Length..];
        Assert.Equal(["record " + value, "put " + value, "probe 0", "probe 1", "probe 2", "charge"], events);
        Assert.Equal(43, value.Length);
        Assert.Equal([Name], acme.Identifiers);
        Assert.Equal(Base64Url(PemBlocks.First(csr, "CERTIFICATE REQUEST")!.Value.Der), acme.FinalizedCsr);
        // Spike check 4: the CA's PEM text is stored exactly as served.
        Assert.Equal(acme.Chain, issued.Certificate);
        Assert.Equal(Now + (30 * 86400), issued.ExpiresAt);
    }

    [Fact]
    public async Task An_account_url_other_than_the_stored_one_fails_closed_before_any_order()
    {
        acme.AccountUri = Staging + "/acme/acct/43";

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(Issue);

        Assert.Equal("acme_account_mismatch", failure.Message);
        Assert.DoesNotContain("POST /acme/new-order", acme.Requests);
    }

    [Theory]
    [InlineData(AcmeProblemException.AccountDoesNotExist, true)]
    [InlineData(AcmeProblemException.Unauthorized, true)]
    [InlineData(AcmeProblemException.RateLimited, false)]
    public async Task Account_and_rate_limit_problems_keep_their_type(string type, bool onAccount)
    {
        if (onAccount)
        {
            acme.AccountProblem = type;
        }
        else
        {
            acme.OrderProblem = type;
        }

        var failure = await Assert.ThrowsAsync<AcmeProblemException>(Issue);

        Assert.Equal(type, failure.Type);
        Assert.Empty(events);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("two")]
    public async Task An_order_for_anything_but_exactly_the_device_name_stops_before_dns(string authorizations)
    {
        acme.Authorizations = authorizations == "two"
            ? [Name, Name]
            : ["d-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.tempo.tinyrobotcompany.io"];

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(Issue);

        Assert.Equal("unexpected_acme_identifier", failure.Message);
        Assert.Empty(events);
    }

    [Fact]
    public async Task A_record_that_never_appears_times_out_after_150_seconds_without_answering()
    {
        propagated = _ => false;

        var failure = await Assert.ThrowsAsync<TimeoutException>(Issue);

        Assert.Equal("dns_propagation_timeout", failure.Message);
        Assert.False(acme.ChallengeAnswered);
        Assert.DoesNotContain("charge", events);
        Assert.Equal(Now + 150, time.GetUtcNow().ToUnixTimeSeconds());
    }

    [Fact]
    public async Task A_failed_challenge_is_not_charged()
    {
        acme.ChallengeStatus = "invalid";

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(Issue);

        Assert.Equal("acme_challenge_invalid", failure.Message);
        Assert.DoesNotContain("charge", events);
        Assert.Null(acme.FinalizedCsr);
    }

    [Theory]
    [InlineData("processing", typeof(TimeoutException), "acme_finalize_timeout")]
    [InlineData("invalid", typeof(InvalidOperationException), "acme_order_invalid")]
    public async Task An_order_that_does_not_become_valid_within_90_seconds_fails(string status, Type expected, string message)
    {
        acme.OrderStatusAfterFinalize = status;

        var failure = await Assert.ThrowsAnyAsync<Exception>(Issue);

        Assert.IsType(expected, failure);
        Assert.Equal(message, failure.Message);
        Assert.Contains("charge", events);
    }

    [Fact]
    public async Task A_failed_certificate_download_keeps_its_problem_type()
    {
        acme.CertificateProblem = AcmeProblemException.Unauthorized;

        var failure = await Assert.ThrowsAsync<AcmeProblemException>(Issue);

        Assert.Equal(AcmeProblemException.Unauthorized, failure.Type);
    }

    [Fact]
    public async Task A_name_the_ca_never_validates_times_out_after_90_seconds_without_a_charge()
    {
        acme.PendingAuthorizationPolls = int.MaxValue;

        var failure = await Assert.ThrowsAsync<TimeoutException>(Issue);

        Assert.Equal("acme_validation_timeout", failure.Message);
        Assert.DoesNotContain("charge", events);
    }

    [Fact]
    public async Task A_slow_validation_still_leaves_finalize_its_full_90_seconds()
    {
        acme.PendingAuthorizationPolls = 40;
        acme.ProcessingOrderPolls = 40;

        var issued = await Issue();

        Assert.Equal(acme.Chain, issued.Certificate);
    }

    [Fact]
    public async Task An_invalid_csr_is_refused_before_contacting_the_ca()
    {
        await Assert.ThrowsAsync<RejectedRequestException>(() => Issuer().IssueAsync(Name, "not a csr", new Progress(events), Token));

        Assert.Empty(acme.Requests);
    }

    [Fact]
    public void The_factory_needs_a_known_environment_and_staging_roots_on_staging()
    {
        var factory = new AcmeIssuerFactory(new HttpClient(acme), new Probe(events, propagated), time);

        Assert.Throws<ArgumentException>(() => factory.Create(Account("test", root.ExportCertificatePem()), new Dns(events)));
        Assert.Throws<InvalidOperationException>(() => factory.Create(Account("staging", null), new Dns(events)));
        Assert.NotNull(factory.Create(Account("production", null), new Dns(events)));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static AcmeAccount Account(string environment, string? roots) =>
        new(environment, AccountKey.ExportPkcs8PrivateKeyPem(), Staging + "/acme/acct/42", roots);

    private ICertificateIssuer Issuer() =>
        new AcmeIssuerFactory(new HttpClient(acme), new Probe(events, propagated), time)
            .Create(Account("staging", root.ExportCertificatePem()), new Dns(events));

    private Task<IssuedCertificate> Issue() => Issuer().IssueAsync(Name, csr, new Progress(events), Token);

    private sealed class Progress(List<string> events) : IIssuanceProgress
    {
        public Task RecordChallengeAsync(string value, CancellationToken cancellationToken)
        {
            events.Add("record " + value);
            return Task.CompletedTask;
        }

        public Task ChargeAsync(CancellationToken cancellationToken)
        {
            events.Add("charge");
            return Task.CompletedTask;
        }
    }

    private sealed class Dns(List<string> events) : IDnsProvider
    {
        public Task PutChallengeAsync(string hostname, string value, CancellationToken cancellationToken)
        {
            Assert.Equal(Name, hostname);
            events.Add("put " + value);
            return Task.CompletedTask;
        }

        public Task RemoveChallengeAsync(string hostname, string value, CancellationToken cancellationToken) => throw new InvalidOperationException("The issuer never cleans up.");

        public Task SetAddressAsync(string hostname, string address, IReadOnlyCollection<string> stale, CancellationToken cancellationToken) => throw new InvalidOperationException("The issuer never sets addresses.");
    }

    private sealed class Probe(List<string> events, Func<int, bool> propagated) : ITxtProbe
    {
        private int attempts;

        public Task<bool> HasValueAsync(string name, string value, CancellationToken cancellationToken)
        {
            Assert.Equal("_acme-challenge." + Name, name);
            var attempt = attempts++;
            if (attempt < 3)
            {
                events.Add("probe " + attempt);
            }

            return Task.FromResult(propagated(attempt));
        }
    }

    /// <summary>A clock whose timers fire at once, moving time forward by their due time.</summary>
    private sealed class SteppingTime(long start) : TimeProvider
    {
        private long now = start;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Interlocked.Read(ref now));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Interlocked.Add(ref now, (long)dueTime.TotalSeconds);
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }

            return new Inert();
        }

        private sealed class Inert : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
