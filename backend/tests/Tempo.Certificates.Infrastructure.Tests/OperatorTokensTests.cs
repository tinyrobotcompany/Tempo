using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class OperatorTokensTests
{
    private const long Now = 1_800_000_000;
    private static readonly ApprovalPolicy Factory = new("tempo-operator-factory", "1001", "2002", "tempo-factory");

    private readonly RSA github = RSA.Create(2048);
    private readonly Jwks jwks;
    private readonly Clock time = new();

    public OperatorTokensTests() => jwks = new Jwks(github);

    [Fact]
    public async Task A_token_from_the_approved_workflow_is_accepted_once_verified()
    {
        var approval = await Verifier().VerifyAsync(Mint(), Factory, Token);

        Assert.Equal(("jti-1", Now + 300), (approval.Id, approval.Expires));
    }

    [Theory]
    [InlineData("iss", "https://token.actions.githubusercontent.com.example.com")]
    [InlineData("aud", "tempo-operator-ca-account")]
    [InlineData("repository_id", "1002")]
    [InlineData("repository_owner_id", "2003")]
    [InlineData("environment", "tempo-restore")]
    [InlineData("ref", "refs/heads/feature")]
    [InlineData("jti", "")]
    public async Task Any_claim_other_than_the_routes_is_refused(string claim, string value) =>
        await Refused(Mint(claims => claims[claim] = value));

    [Theory]
    [InlineData("exp", Now)]
    [InlineData("nbf", Now + 61)]
    public async Task An_expired_or_future_token_is_refused(string claim, long value) =>
        await Refused(Mint(claims => claims[claim] = value));

    [Fact]
    public async Task A_missing_claim_is_refused() =>
        await Refused(Mint(claims => claims.Remove("environment")));

    [Fact]
    public async Task A_token_signed_by_another_key_or_tampered_is_refused()
    {
        await Refused(Mint(signer: RSA.Create(2048)));
        var parts = Mint().Split('.');
        var forged = Encode(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Decode(parts[1])).Replace("tempo-factory", "tempo-restore", StringComparison.Ordinal)));
        await Refused(parts[0] + "." + forged + "." + parts[2]);
    }

    [Theory]
    [InlineData("""{"alg":"none","kid":"k1"}""")]
    [InlineData("""{"alg":"HS256","kid":"k1"}""")]
    [InlineData("""{"alg":"RS256","kid":"unknown"}""")]
    [InlineData("""{"alg":"RS256"}""")]
    public async Task Only_rs256_with_a_published_key_is_accepted(string header) =>
        await Refused(Mint(header: header));

    [Theory]
    [InlineData("")]
    [InlineData("a.b")]
    [InlineData("a.b.c.d")]
    [InlineData("!!.!!.!!")]
    public async Task Malformed_tokens_are_refused(string token) =>
        await Refused(token);

    [Fact]
    public async Task Published_keys_are_cached_and_refetched_once_for_a_new_key()
    {
        var verifier = Verifier();
        await verifier.VerifyAsync(Mint(), Factory, Token);
        await verifier.VerifyAsync(Mint(), Factory, Token);
        Assert.Equal(1, jwks.Fetches);

        var rotated = RSA.Create(2048);
        jwks.Add("k2", rotated);
        await verifier.VerifyAsync(Mint(signer: rotated, header: """{"alg":"RS256","kid":"k2"}"""), Factory, Token);
        await Refused(Mint(header: """{"alg":"RS256","kid":"k3"}"""), verifier);
        Assert.Equal(2, jwks.Fetches);

        time.Now += 3601;
        await verifier.VerifyAsync(Mint(), Factory, Token);
        Assert.Equal(3, jwks.Fetches);
    }

    [Fact]
    public async Task An_unreachable_key_endpoint_refuses_the_token()
    {
        jwks.Down = true;

        await Refused(Mint());
    }

    [Theory]
    [InlineData("https://storage.azure.com", true)]
    [InlineData("https://storage.azure.com/", true)]
    [InlineData("https://vault.azure.net", false)]
    public void The_data_plane_prefilter_checks_audience_tenant_and_principal(string audience, bool matches)
    {
        var token = Unsigned(new JsonObject { ["aud"] = audience, ["tid"] = "tenant", ["oid"] = "factory", ["exp"] = Now + 600 });

        Assert.Equal(matches, DataPlaneToken.Matches(token, "https://storage.azure.com", "tenant", "factory"));
        Assert.False(DataPlaneToken.Matches(token, "https://storage.azure.com", "tenant", "restore"));
        Assert.False(DataPlaneToken.Matches(token, "https://storage.azure.com", "other", "factory"));
        Assert.False(DataPlaneToken.Matches("not a token", "https://storage.azure.com", "tenant", "factory"));
    }

    // Azure issues Key Vault tokens with Key Vault's application ID as the audience, not its URL
    // (az account get-access-token --resource https://vault.azure.net, 2026-12-17): the CA bootstrap
    // relay failed with token_mismatch on exactly such a token.
    [Theory]
    [InlineData("cfa8b339-82a2-471a-a3c9-0fc0be7a4093", "https://vault.azure.net", true)]
    [InlineData("https://vault.azure.net", "https://vault.azure.net", true)]
    [InlineData("https://vault.azure.net/", "https://vault.azure.net", true)]
    [InlineData("cfa8b339-82a2-471a-a3c9-0fc0be7a4093", "https://storage.azure.com", false)]
    [InlineData("e406a681-f3d4-42a8-90b6-c2b029497af1", "https://vault.azure.net", false)]
    [InlineData("00000000-0000-0000-0000-000000000000", "https://vault.azure.net", false)]
    public void The_data_plane_prefilter_accepts_each_resource_s_issued_audience_only(string audience, string resource, bool matches)
    {
        var token = Unsigned(new JsonObject { ["aud"] = audience, ["tid"] = "tenant", ["oid"] = "bootstrap", ["exp"] = Now + 600 });

        Assert.Equal(matches, DataPlaneToken.Matches(token, resource, "tenant", "bootstrap"));
    }

    [Fact]
    public async Task The_callers_token_is_used_as_is_for_this_request()
    {
        var credential = DataPlaneToken.Credential(Unsigned(new JsonObject { ["exp"] = Now + 600 }));

        var token = await credential.GetTokenAsync(new TokenRequestContext(["https://storage.azure.com/.default"]), Token);

        Assert.Equal(Now + 600, token.ExpiresOn.ToUnixTimeSeconds());
        Assert.Equal(token.Token, credential.GetToken(new TokenRequestContext(["https://storage.azure.com/.default"]), Token).Token);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private GitHubApprovalVerifier Verifier() => new(new HttpClient(jwks), time);

    private async Task Refused(string token, GitHubApprovalVerifier? verifier = null)
    {
        var failure = await Assert.ThrowsAsync<RejectedRequestException>(() => (verifier ?? Verifier()).VerifyAsync(token, Factory, Token));
        Assert.Equal(("approval_invalid", 401), (failure.Code, failure.Status));
    }

    private string Mint(Action<JsonObject>? change = null, RSA? signer = null, string header = """{"alg":"RS256","kid":"k1","typ":"JWT"}""")
    {
        var claims = new JsonObject
        {
            ["iss"] = "https://token.actions.githubusercontent.com",
            ["aud"] = "tempo-operator-factory",
            ["repository_id"] = "1001",
            ["repository_owner_id"] = "2002",
            ["environment"] = "tempo-factory",
            ["ref"] = "refs/heads/main",
            ["jti"] = "jti-1",
            ["nbf"] = time.Now - 10,
            ["exp"] = time.Now + 300,
        };
        change?.Invoke(claims);
        var signed = Encode(Encoding.UTF8.GetBytes(header)) + "." + Encode(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        return signed + "." + Encode((signer ?? github).SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static string Unsigned(JsonObject claims) =>
        Encode("""{"alg":"RS256"}"""u8.ToArray()) + "." + Encode(Encoding.UTF8.GetBytes(claims.ToJsonString())) + ".c2ln";

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string text) =>
        Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - (text.Length % 4)) % 4));

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; } = OperatorTokensTests.Now;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }

    /// <summary>GitHub's published OIDC keys.</summary>
    private sealed class Jwks : HttpMessageHandler
    {
        private readonly Dictionary<string, RSA> keys = [];

        public Jwks(RSA key) => keys["k1"] = key;

        public int Fetches { get; private set; }

        public bool Down { get; set; }

        public void Add(string id, RSA key) => keys[id] = key;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://token.actions.githubusercontent.com/.well-known/jwks", request.RequestUri!.ToString());
            Fetches++;
            if (Down)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            var published = new JsonArray([.. keys.Select(entry =>
            {
                var parameters = entry.Value.ExportParameters(false);
                return (JsonNode)new JsonObject { ["kty"] = "RSA", ["kid"] = entry.Key, ["alg"] = "RS256", ["use"] = "sig", ["n"] = Encode(parameters.Modulus!), ["e"] = Encode(parameters.Exponent!) };
            })]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["keys"] = published }.ToJsonString()) });
        }
    }
}
