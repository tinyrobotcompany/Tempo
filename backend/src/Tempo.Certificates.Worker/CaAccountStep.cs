using System.Text.Json.Nodes;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Worker;

/// <summary>
/// <c>POST /operator/v1/ca-account</c> (design 3.4): the idempotent per-CA
/// account bootstrap, with the bootstrap identity's Key Vault token from the
/// approval-gated <c>tempo-ca-bootstrap</c> environment. The app holds no
/// Secrets Officer rights itself.
/// </summary>
public sealed class CaAccountStep(Func<TokenCredential, IBootstrapVault> vault, IAcmeRegistrar registrar, string principalId, OperatorOptions options, ILogger logger) : IOperatorStep
{
    public string Name => "ca-account";

    public string Resource => "https://vault.azure.net";

    public string PrincipalId => principalId;

    public ApprovalPolicy Policy { get; } = new("tempo-operator-ca-account", options.RepositoryId, options.RepositoryOwnerId, "tempo-ca-bootstrap");

    public async Task<Func<CancellationToken, Task<JsonObject>>> PrepareAsync(JsonObject input, TokenCredential caller, CancellationToken cancellationToken)
    {
        var ca = Text(input, "ca");
        var contact = Text(input, "contact");
        var terms = Text(input, "accepted_terms");
        var dns = Credentials(input["dns_credentials"], input.ContainsKey("dns_credentials"));
        CaAccountBootstrap.Validate(ca, contact, dns);
        if (terms.Length == 0)
        {
            throw new RejectedRequestException("invalid_request");
        }

        var target = vault(caller);
        // The positive check: Azure must accept the caller's token for a vault read.
        await target.GetAsync(CloudIssuer.AccountKeySecret, cancellationToken).ConfigureAwait(false);
        return async token =>
        {
            var result = await new CaAccountBootstrap(target, registrar, logger).RunAsync(ca, contact, terms, dns, token).ConfigureAwait(false);
            return new JsonObject { ["ca"] = result.Ca, ["created"] = result.Created };
        };
    }

    private static DnsCredentials? Credentials(JsonNode? node, bool present)
    {
        if (!present)
        {
            return null;
        }

        if (node is not JsonObject credentials || credentials.Count != 2)
        {
            throw new RejectedRequestException("invalid_request");
        }

        return new DnsCredentials(Text(credentials, "key"), Text(credentials, "secret"));
    }

    private static string Text(JsonObject input, string name) =>
        input[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw new RejectedRequestException("invalid_request");
}
