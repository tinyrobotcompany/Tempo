using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Application.Tests;

public sealed class FactoryAdmissionTests
{
    [Fact]
    [Trait("python", "manufacturing.py::main")]
    public void A_public_key_and_serial_become_an_enabled_registry_entry()
    {
        using var device = new TestDevice();

        var entry = FactoryAdmission.Admit(device.PublicKeyPem, "TEMPO-0001", TestDevice.Suffix, TestDevice.Now);

        Assert.Equal(new RegistryEntry(device.Id, device.PublicKeyPem, device.Hostname, "TEMPO-0001", TestDevice.Now), entry);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public void A_missing_or_long_serial_is_refused(string? serial)
    {
        using var device = new TestDevice();

        var failure = Assert.Throws<RejectedRequestException>(() => FactoryAdmission.Admit(device.PublicKeyPem, serial, TestDevice.Suffix, TestDevice.Now));

        Assert.Equal(("invalid_serial", 400), (failure.Code, failure.Status));
    }

    [Theory]
    [InlineData("-----BEGIN PUBLIC KEY-----\nnot a key\n-----END PUBLIC KEY-----\n")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nMC4CAQAwBQYDK2VwBCIEIA==\n-----END PRIVATE KEY-----\n")]
    [InlineData(null)]
    public void Anything_but_a_p256_public_key_is_refused(string? pem)
    {
        var failure = Assert.Throws<RejectedRequestException>(() => FactoryAdmission.Admit(pem, "TEMPO-0001", TestDevice.Suffix, TestDevice.Now));

        Assert.Equal("invalid_public_key", failure.Code);
    }

    [Fact]
    public void A_private_key_is_never_accepted_even_with_a_valid_curve()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);

        Assert.Throws<RejectedRequestException>(() => FactoryAdmission.Admit(key.ExportPkcs8PrivateKeyPem(), "TEMPO-0001", TestDevice.Suffix, TestDevice.Now));
    }
}
