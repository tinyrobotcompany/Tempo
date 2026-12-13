using System.Text.Json.Nodes;
using Azure.Core;
using Tempo.Certificates.Application;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Worker;

/// <summary>
/// <c>POST /operator/v1/factory</c>: registers a device from its public key and
/// serial, with the factory identity's storage token from the approval-gated
/// <c>tempo-factory</c> environment. The app's own identity never writes the registry.
/// </summary>
public sealed class FactoryStep(Func<TokenCredential, IOperatorRegistry> registry, string suffix, string principalId, OperatorOptions options, TimeProvider time) : IOperatorStep
{
    public string Name => "factory";

    public string Resource => "https://storage.azure.com";

    public string PrincipalId => principalId;

    public ApprovalPolicy Policy { get; } = new("tempo-operator-factory", options.RepositoryId, options.RepositoryOwnerId, "tempo-factory");

    public async Task<Func<CancellationToken, Task<JsonObject>>> PrepareAsync(JsonObject input, TokenCredential caller, CancellationToken cancellationToken)
    {
        var entry = FactoryAdmission.Admit(Text(input, "public_key"), Text(input, "serial"), suffix, time.GetUtcNow().ToUnixTimeSeconds());
        var target = registry(caller);
        await target.CheckAccessAsync(cancellationToken).ConfigureAwait(false);
        return async token =>
        {
            await target.RegisterAsync(entry, token).ConfigureAwait(false);
            return new JsonObject { ["hostname"] = entry.Hostname };
        };
    }

    private static string? Text(JsonObject input, string name) =>
        input[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
