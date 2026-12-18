using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure;

/// <summary>What an operator route's GitHub OIDC approval token must say (design 1.4, D1).</summary>
public sealed record ApprovalPolicy(string Audience, string RepositoryId, string RepositoryOwnerId, string Environment);

/// <summary>A verified approval: its single-use id and expiry.</summary>
public sealed record Approval(string Id, long Expires);

/// <summary>
/// Verifies a GitHub Actions OIDC token against GitHub's published keys. This
/// is the only authorization decision the operator routes make: only a job of
/// this repository, on main, in the route's approval-gated environment can
/// mint one. Every failure is the same <c>approval_invalid</c>.
/// </summary>
public sealed class GitHubApprovalVerifier(HttpClient http, TimeProvider time)
{
    public const string Issuer = "https://token.actions.githubusercontent.com";

    private const long CacheSeconds = 3600;
    private const long MissRefetchSeconds = 60;
    private const long ClockSkewSeconds = 60;
    private static readonly Uri Keys = new(Issuer + "/.well-known/jwks");

    private readonly SemaphoreSlim gate = new(1, 1);
    private Dictionary<string, RSAParameters> keys = [];
    private long? fetchedAt;
    private long? missRefetchedAt;

    public async Task<Approval> VerifyAsync(string token, ApprovalPolicy policy, CancellationToken cancellationToken)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3)
            {
                throw Invalid();
            }

            var header = JwtPart(parts[0]);
            if ((string?)header["alg"] != "RS256" || header["kid"] is not JsonValue id || !id.TryGetValue<string>(out var kid))
            {
                throw Invalid();
            }

            using var rsa = RSA.Create(await KeyAsync(kid, cancellationToken).ConfigureAwait(false) ?? throw Invalid());
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                throw Invalid();
            }

            var claims = JwtPart(parts[1]);
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            if (Text(claims, "iss") != Issuer || Text(claims, "aud") != policy.Audience
                || Text(claims, "repository_id") != policy.RepositoryId || Text(claims, "repository_owner_id") != policy.RepositoryOwnerId
                || Text(claims, "environment") != policy.Environment || Text(claims, "ref") != "refs/heads/main"
                || Text(claims, "jti") is not { Length: > 0 } jti
                || Number(claims, "exp") is not { } expires || expires <= now
                || Number(claims, "nbf") is not { } notBefore || notBefore > now + ClockSkewSeconds)
            {
                throw Invalid();
            }

            return new Approval(jti, expires);
        }
        catch (Exception failure) when (failure is FormatException or JsonException or HttpRequestException or CryptographicException or InvalidOperationException or ArgumentException)
        {
            throw Invalid();
        }
    }

    /// <summary>The published key, cached for an hour; an unknown key id refetches at most once a minute.</summary>
    private async Task<RSAParameters?> KeyAsync(string kid, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            var stale = fetchedAt is not { } fetched || now - fetched >= CacheSeconds;
            if (stale || (!keys.ContainsKey(kid) && (missRefetchedAt is not { } missed || now - missed >= MissRefetchSeconds)))
            {
                if (!stale)
                {
                    missRefetchedAt = now;
                }

                using var response = await http.GetAsync(Keys, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var published = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!["keys"]!.AsArray();
                keys = published.OfType<JsonObject>()
                    .Where(key => (string?)key["kty"] == "RSA" && key["kid"] is not null)
                    .ToDictionary(key => (string)key["kid"]!, key => new RSAParameters { Modulus = Base64Url((string)key["n"]!), Exponent = Base64Url((string)key["e"]!) }, StringComparer.Ordinal);
                fetchedAt = now;
            }

            return keys.TryGetValue(kid, out var parameters) ? parameters : null;
        }
        finally
        {
            gate.Release();
        }
    }

    internal static JsonObject JwtPart(string part) =>
        JsonNode.Parse(Base64Url(part)) as JsonObject ?? throw new FormatException("A JWT part is not a JSON object.");

    internal static string? Text(JsonObject claims, string name) =>
        claims[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static byte[] Base64Url(string text) =>
        Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - (text.Length % 4)) % 4));

    private static long? Number(JsonObject claims, string name) =>
        claims[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static RejectedRequestException Invalid() => new("approval_invalid", 401);
}

/// <summary>
/// The caller's Azure data-plane token. Its claims are read unverified only to
/// reject obvious mistakes early; Azure itself verifies it on first use.
/// </summary>
public static class DataPlaneToken
{
    // Azure issues Key Vault tokens with Key Vault's first-party application ID as
    // the audience rather than its URL (seen live on 2026-12-17).
    private const string KeyVaultApplicationId = "cfa8b339-82a2-471a-a3c9-0fc0be7a4093";

    public static bool Matches(string token, string audience, string tenantId, string objectId)
    {
        try
        {
            var claims = GitHubApprovalVerifier.JwtPart(token.Split('.') is { Length: 3 } parts ? parts[1] : throw new FormatException());
            var issued = GitHubApprovalVerifier.Text(claims, "aud")?.TrimEnd('/');
            var resource = audience.TrimEnd('/');
            return (issued == resource || (resource == "https://vault.azure.net" && issued == KeyVaultApplicationId))
                && GitHubApprovalVerifier.Text(claims, "tid") == tenantId
                && GitHubApprovalVerifier.Text(claims, "oid") == objectId;
        }
        catch (Exception failure) when (failure is FormatException or JsonException)
        {
            return false;
        }
    }

    /// <summary>A credential that only ever returns this token, for one request.</summary>
    public static TokenCredential Credential(string token)
    {
        var claims = GitHubApprovalVerifier.JwtPart(token.Split('.')[1]);
        var expires = claims["exp"] is JsonValue value && value.TryGetValue<long>(out var seconds) ? seconds : 0;
        return new Fixed(new AccessToken(token, DateTimeOffset.FromUnixTimeSeconds(expires)));
    }

    private sealed class Fixed(AccessToken token) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => token;

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(token);
    }
}
