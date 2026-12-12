namespace Tempo.Certificates.Application;

/// <summary>The DNS provider's API credentials, stored as <c>{"key", "secret"}</c> in <c>spaceship-credentials</c>.</summary>
public sealed record DnsCredentials(string Key, string Secret);

/// <summary>Creates the DNS provider for one worker cycle.</summary>
public interface IDnsProviderFactory
{
    /// <param name="authenticationFailed">Called when the provider rejects the credentials (401 or 403), so the next cycle reads them again.</param>
    IDnsProvider Create(DnsCredentials credentials, Action authenticationFailed);
}

/// <summary>A CA account: the environment (<c>staging</c> or <c>production</c>), its key, its URI and, on staging, the extra trusted roots.</summary>
public sealed record AcmeAccount(string Environment, string KeyPem, string Uri, string? StagingRoots);

/// <summary>Creates an ACME DNS-01 issuer bound to one account.</summary>
public interface IAcmeIssuerFactory
{
    ICertificateIssuer Create(AcmeAccount account, IDnsProvider dns);
}

/// <summary>An ACME problem document (RFC 8555 section 6.7); <see cref="Type"/> is its full URN.</summary>
public sealed class AcmeProblemException(string type) : Exception(type)
{
    public const string Unauthorized = "urn:ietf:params:acme:error:unauthorized";
    public const string AccountDoesNotExist = "urn:ietf:params:acme:error:accountDoesNotExist";
    public const string RateLimited = "urn:ietf:params:acme:error:rateLimited";

    public string Type { get; } = type;
}

/// <summary>The named secret does not exist.</summary>
public sealed class SecretNotFoundException(string name) : Exception("Secret not found: " + name)
{
    public string Name { get; } = name;
}
