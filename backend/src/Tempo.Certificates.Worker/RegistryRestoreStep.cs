using System.Text.Json.Nodes;
using Azure.Core;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Worker;

/// <summary>
/// <c>POST /operator/v1/registry-restore</c> (design 9), body
/// <c>{"backup":"&lt;name&gt;"|null,"apply":false}</c>, with the restore
/// identity's storage token from the approval-gated <c>tempo-restore</c>
/// environment. Without a name it lists the ten newest backups; with one it
/// compares, and with <c>apply</c> only adds missing rows. Never updates;
/// <c>DeviceState</c> is untouched.
/// </summary>
public sealed class RegistryRestoreStep(Func<TokenCredential, IBackupBlobs> blobs, Func<TokenCredential, IRegistryRows> registry, string suffix, string principalId, OperatorOptions options, ILogger logger) : IOperatorStep
{
    private const int Listed = 10;

    public string Name => "registry-restore";

    public string Resource => "https://storage.azure.com";

    public string PrincipalId => principalId;

    public ApprovalPolicy Policy { get; } = new("tempo-operator-registry-restore", options.RepositoryId, options.RepositoryOwnerId, "tempo-restore");

    public async Task<Func<CancellationToken, Task<JsonObject>>> PrepareAsync(JsonObject input, TokenCredential caller, CancellationToken cancellationToken)
    {
        var backup = input["backup"] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var name) && RegistryBackup.NamePattern.IsMatch(name) => name,
            _ => throw new RejectedRequestException("invalid_request"),
        };
        var apply = input["apply"] switch
        {
            null => false,
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
            _ => throw new RejectedRequestException("invalid_request"),
        };

        var source = blobs(caller);
        // The positive check: Azure must accept the caller's token for a listing.
        var names = await source.NamesAsync(cancellationToken).ConfigureAwait(false);
        if (backup is null)
        {
            return _ => Task.FromResult(new JsonObject { ["backups"] = new JsonArray([.. names.TakeLast(Listed).Select(name => (JsonNode)name)]) });
        }

        if (!names.Contains(backup, StringComparer.Ordinal))
        {
            throw new RejectedRequestException("backup_not_found", 404);
        }

        return async token =>
        {
            var rows = RegistryBackup.Parse(await source.ReadAsync(backup, token).ConfigureAwait(false), suffix);
            var result = await RegistryBackup.RestoreAsync(registry(caller), rows, apply, token).ConfigureAwait(false);
            CertificateEvents.RegistryRestore(logger, apply ? "applied" : "checked", result.Missing, result.Differing, result.Identical, result.Created);
            return new JsonObject
            {
                ["backup"] = backup,
                ["applied"] = apply,
                ["missing"] = result.Missing,
                ["differing"] = result.Differing,
                ["identical"] = result.Identical,
                ["created"] = result.Created,
            };
        };
    }
}
