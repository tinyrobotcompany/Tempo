using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Tempo.Certificates.Infrastructure.Tests;

/// <summary>
/// An RFC 8555 server for one order: every POST must be an RS256 JWS by the
/// account key with a fresh nonce, and after account lookup must use its kid.
/// The chain is served as the exact text in <see cref="Chain"/>.
/// </summary>
internal sealed class FakeAcme(RSA accountKey, string host) : HttpMessageHandler
{
    private readonly HashSet<string> issuedNonces = [];
    private int nonce;

    public string AccountUri { get; set; } = host + "/acme/acct/42";

    public const string Terms = "https://letsencrypt.org/documents/LE-SA-v1.5-February-24-2025.pdf";

    /// <summary>Whether the account key is already registered (onlyReturnExisting finds it).</summary>
    public bool Registered { get; set; } = true;

    /// <summary>The contact of the last registration.</summary>
    public string? Contact { get; private set; }

    /// <summary>The problem type newAccount answers with (for example accountDoesNotExist).</summary>
    public string? AccountProblem { get; set; }

    /// <summary>The problem type newOrder answers with (for example rateLimited).</summary>
    public string? OrderProblem { get; set; }

    /// <summary>The problem type the certificate download answers with.</summary>
    public string? CertificateProblem { get; set; }

    public List<string> Identifiers { get; } = [];

    public string ChallengeStatus { get; set; } = "valid";

    /// <summary>How many authorization polls after the answer still report pending.</summary>
    public int PendingAuthorizationPolls { get; set; }

    /// <summary>How many order polls after finalize still report processing.</summary>
    public int ProcessingOrderPolls { get; set; }

    public string OrderStatusAfterFinalize { get; set; } = "valid";

    /// <summary>Authorization identifiers the new order lists; defaults to the requested name.</summary>
    public List<string>? Authorizations { get; set; }

    public string Chain { get; set; } = "";

    public string? FinalizedCsr { get; private set; }

    public bool ChallengeAnswered { get; private set; }

    public List<string> Requests { get; } = [];

    public string Directory => host + "/directory";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add(request.Method.Method + " " + path);
        if (request.Method == HttpMethod.Get && path == "/directory")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["newNonce"] = host + "/acme/new-nonce",
                ["newAccount"] = host + "/acme/new-acct",
                ["newOrder"] = host + "/acme/new-order",
                ["revokeCert"] = host + "/acme/revoke-cert",
                ["keyChange"] = host + "/acme/key-change",
                ["meta"] = new JsonObject { ["termsOfService"] = Terms },
            });
        }

        if (path == "/acme/new-nonce")
        {
            return WithNonce(new HttpResponseMessage(HttpStatusCode.OK));
        }

        var (header, payload) = Verify(await request.Content!.ReadAsStringAsync(cancellationToken), request.RequestUri);
        if (path == "/acme/new-acct")
        {
            Assert.NotNull(header["jwk"]);
            if (AccountProblem is not null)
            {
                return Problem(AccountProblem);
            }

            var lookup = payload!["onlyReturnExisting"] is JsonValue only && only.GetValue<bool>();
            if (lookup && !Registered)
            {
                return Problem("urn:ietf:params:acme:error:accountDoesNotExist");
            }

            if (!lookup)
            {
                Assert.True((bool)payload["termsOfServiceAgreed"]!);
                Contact = (string?)payload["contact"]!.AsArray().Single();
                Registered = true;
            }

            var account = Json(lookup ? HttpStatusCode.OK : HttpStatusCode.Created, new JsonObject { ["status"] = "valid" });
            account.Headers.Location = new Uri(AccountUri);
            return account;
        }

        Assert.Equal(AccountUri, (string?)header["kid"]);
        switch (path)
        {
            case "/acme/new-order":
                if (OrderProblem is not null)
                {
                    return Problem(OrderProblem);
                }

                Identifiers.AddRange(payload!["identifiers"]!.AsArray().Select(identifier => (string)identifier!["value"]!));
                Authorizations ??= [.. Identifiers];
                var created = Json(HttpStatusCode.Created, Order("pending"));
                created.Headers.Location = new Uri(host + "/acme/order/1");
                return created;
            case "/acme/order/1":
                return Json(HttpStatusCode.OK, Order(FinalizedCsr is null ? "ready" : ProcessingOrderPolls-- > 0 ? "processing" : OrderStatusAfterFinalize));
            case "/acme/order/1/finalize":
                FinalizedCsr = (string)payload!["csr"]!;
                return Json(HttpStatusCode.OK, Order("processing"));
            case "/acme/chall/1":
                ChallengeAnswered = true;
                return Json(HttpStatusCode.OK, Challenge("processing"));
            case "/acme/cert/1":
                if (CertificateProblem is not null)
                {
                    return Problem(CertificateProblem);
                }

                var chain = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Chain, Encoding.UTF8) };
                chain.Content.Headers.ContentType = new("application/pem-certificate-chain");
                return WithNonce(chain);
            default:
                var index = int.Parse(path["/acme/authz/".Length..], System.Globalization.CultureInfo.InvariantCulture);
                var pending = ChallengeAnswered && PendingAuthorizationPolls-- > 0;
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["status"] = pending ? "pending" : ChallengeAnswered && ChallengeStatus == "valid" ? "valid" : ChallengeAnswered && ChallengeStatus == "invalid" ? "invalid" : "pending",
                    ["identifier"] = new JsonObject { ["type"] = "dns", ["value"] = Authorizations![index] },
                    ["challenges"] = new JsonArray(
                        new JsonObject { ["type"] = "http-01", ["url"] = host + "/acme/chall/0", ["token"] = "http-token", ["status"] = "pending" },
                        Challenge(ChallengeAnswered ? ChallengeStatus : "pending")),
                });
        }
    }

    private JsonObject Order(string status)
    {
        var order = new JsonObject
        {
            ["status"] = status,
            ["identifiers"] = new JsonArray([.. Identifiers.Select(name => (JsonNode)new JsonObject { ["type"] = "dns", ["value"] = name })]),
            ["authorizations"] = new JsonArray([.. Authorizations!.Select((_, index) => (JsonNode)(host + "/acme/authz/" + index))]),
            ["finalize"] = host + "/acme/order/1/finalize",
        };
        if (status == "valid")
        {
            order["certificate"] = host + "/acme/cert/1";
        }

        return order;
    }

    private JsonObject Challenge(string status) => new()
    {
        ["type"] = "dns-01",
        ["url"] = host + "/acme/chall/1",
        ["token"] = "dns-token",
        ["status"] = status,
    };

    private (JsonObject Header, JsonObject? Payload) Verify(string body, Uri url)
    {
        var jws = JsonNode.Parse(body)!.AsObject();
        var protectedPart = (string)jws["protected"]!;
        var payloadPart = (string)jws["payload"]!;
        var header = JsonNode.Parse(Base64Url(protectedPart))!.AsObject();
        Assert.Equal("RS256", (string?)header["alg"]);
        Assert.Equal(url.ToString(), (string?)header["url"]);
        Assert.True(issuedNonces.Remove((string)header["nonce"]!), "stale or unknown nonce");
        Assert.True(accountKey.VerifyData(
            Encoding.ASCII.GetBytes(protectedPart + "." + payloadPart),
            Base64Url((string)jws["signature"]!),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));
        return (header, payloadPart.Length == 0 ? null : JsonNode.Parse(Base64Url(payloadPart))!.AsObject());
    }

    private HttpResponseMessage Problem(string type)
    {
        var problem = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(new JsonObject { ["type"] = type, ["detail"] = "account detail", ["status"] = 400 }.ToJsonString(), Encoding.UTF8),
        };
        problem.Content.Headers.ContentType = new("application/problem+json");
        return WithNonce(problem);
    }

    private HttpResponseMessage Json(HttpStatusCode status, JsonObject body)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8) };
        response.Content.Headers.ContentType = new("application/json");
        return WithNonce(response);
    }

    private HttpResponseMessage WithNonce(HttpResponseMessage response)
    {
        var value = "nonce-" + Interlocked.Increment(ref nonce);
        issuedNonces.Add(value);
        response.Headers.Add("Replay-Nonce", value);
        return response;
    }

    private static byte[] Base64Url(string text) =>
        Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - (text.Length % 4)) % 4));
}
