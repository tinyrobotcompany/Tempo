using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using static Tempo.Certificates.Infrastructure.Tests.TestCertificates;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class CertificateChainVerifierTests
{
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly X509Certificate2 root = Root();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("python", "test_adapters.py::test_real_certificate_chain_key_name_and_expiry_validation")]
    public void A_real_chain_is_kept_verbatim_with_lifetime_relative_renewal(bool intermediate)
    {
        var issuer = intermediate ? Intermediate(root) : root;
        var leaf = Leaf(issuer, key);
        var chain = intermediate ? Pem(leaf, issuer) : Pem(leaf);

        var issued = Verify(chain);

        Assert.Equal(chain, issued.Certificate);
        Assert.Equal(Now + (30 * 86400), issued.ExpiresAt);
        Assert.Equal(Now - 60 + ((30 * 86400) + 60) / 2, issued.RenewAfter);
        if (intermediate)
        {
            Assert.Equal("certificate_chain_invalid", Failure(Pem(leaf)));
        }
    }

    [Fact]
    [Trait("python", "test_adapters.py::test_real_certificate_chain_key_name_and_expiry_validation")]
    public void Size_key_and_expiry_are_checked()
    {
        var chain = Pem(Leaf(root, key));

        Assert.Equal("certificate_size", Failure(new string('x', 8192)));
        Assert.Equal("certificate_size", Failure(""));
        Assert.Equal("certificate_key_mismatch", Failure(chain, Csr(ECDsa.Create(ECCurve.NamedCurves.nistP256))));
        Assert.Equal("certificate_chain_invalid", Failure(chain, now: Now + (31 * 86400)));
        Assert.Equal("certificate_lifetime", Failure(chain, now: Now + (30 * 86400) - 3600));
    }

    [Fact]
    public void Renewal_is_at_least_an_hour_away()
    {
        var issued = Verify(Pem(Leaf(root, key)), now: Now + (29 * 86400));

        Assert.Equal(Now + (29 * 86400) + 3600, issued.RenewAfter);
    }

    [Fact]
    public void The_leaf_must_name_only_the_device()
    {
        var other = "d-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.tempo.tinyrobotcompany.io";

        Assert.Equal("certificate_name_mismatch", Failure(Pem(Leaf(root, key, name: other))));
    }

    [Fact]
    public void A_ca_leaf_and_a_leaf_without_server_auth_are_refused()
    {
        Assert.Equal("certificate_chain_invalid", Failure(Pem(Leaf(root, key, authority: true))));
        Assert.Equal("certificate_chain_invalid", Failure(Pem(Leaf(root, key, serverAuth: false))));
    }

    [Fact]
    public void An_untrusted_root_and_text_that_is_no_certificate_are_refused()
    {
        Assert.Equal("certificate_chain_invalid", Failure(Pem(Leaf(Root("other root"), key))));
        Assert.Equal("certificate_chain_invalid", Failure("not a certificate"));
    }

    [Fact]
    public void Staging_roots_are_read_from_pem()
    {
        var roots = CertificateChainVerifier.Roots(root.ExportCertificatePem());

        Assert.Equal(root.Thumbprint, Assert.Single(roots).Thumbprint);
        Assert.Throws<InvalidOperationException>(() => CertificateChainVerifier.Roots("no roots here"));
    }

    private Application.IssuedCertificate Verify(string chain, long now = Now) =>
        CertificateChainVerifier.Verify(chain, Csr(key), Name, now, [root]);

    private string Failure(string chain, string? csr = null, long now = Now) =>
        Assert.Throws<InvalidOperationException>(() => CertificateChainVerifier.Verify(chain, csr ?? Csr(key), Name, now, [root])).Message;
}
