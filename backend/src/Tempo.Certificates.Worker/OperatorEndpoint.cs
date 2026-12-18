using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Worker;

/// <summary>The worker's own host and the repository the approval tokens must come from.</summary>
public sealed record OperatorOptions(string Host, string TenantId, string RepositoryId, string RepositoryOwnerId);

/// <summary>An operator reply, and the code its audit event names (null when nothing is audited).</summary>
public sealed record OperatorResponse(int Status, string Text, string? Code = null);

/// <summary>One privileged operator step behind the caller-token relay.</summary>
public interface IOperatorStep
{
    string Name { get; }

    /// <summary>The data-plane audience the caller's token must be for.</summary>
    string Resource { get; }

    /// <summary>The object id of the role identity the caller's token must belong to; empty if not configured.</summary>
    string PrincipalId { get; }

    /// <summary>The audience of the step's GitHub approval token, <c>tempo-operator-&lt;step&gt;</c>.</summary>
    string Audience { get; }

    /// <summary>The approval-gated GitHub environment the approval token must come from.</summary>
    string Environment { get; }

    /// <summary>Validates the input, then proves with one read that Azure accepts the caller's token; returns the step to run.</summary>
    Task<Func<CancellationToken, Task<JsonObject>>> PrepareAsync(JsonObject input, TokenCredential caller, CancellationToken cancellationToken);
}

/// <summary>
/// The caller-token relay (design 1.4, D1). Fails closed at the first check
/// that fails: the GitHub approval token, then an early sanity check of the
/// data-plane token's claims, then one read by Azure itself with that token,
/// and only then is the approval consumed and the step run. Neither token is
/// ever logged, stored or kept beyond this request. Every outcome on the
/// worker's host is audited by step and code. Without its settings the relay
/// serves nothing, so it can never stop the worker's lanes from starting.
/// </summary>
public sealed class OperatorEndpoint(
    OperatorOptions? options,
    Func<string, ApprovalPolicy, CancellationToken, Task<Approval>> verify,
    Func<Approval, CancellationToken, Task<bool>> claim,
    ILogger logger)
{
    private const int MaxBodyBytes = 8192;
    private static readonly OperatorResponse NotServed = new(404, """{"detail":"Not Found"}""");

    private readonly ConcurrentDictionary<string, SemaphoreSlim> inFlight = new(StringComparer.Ordinal);

    public async Task<OperatorResponse> RunAsync(HttpRequest request, IOperatorStep step, CancellationToken cancellationToken)
    {
        // Never on the enroll domain or any other name: only the worker's own host.
        if (options is null || step.PrincipalId.Length == 0 || !string.Equals(request.Host.Host, options.Host, StringComparison.OrdinalIgnoreCase))
        {
            return NotServed;
        }

        var response = await AdmitAsync(request, step, options, cancellationToken).ConfigureAwait(false);
        if (response.Status == 200)
        {
            CertificateEvents.OperatorStepCompleted(logger, step.Name);
        }
        else
        {
            CertificateEvents.OperatorStepFailed(logger, step.Name, response.Code!);
        }

        return response;
    }

    private async Task<OperatorResponse> AdmitAsync(HttpRequest request, IOperatorStep step, OperatorOptions relay, CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsPost(request.Method))
        {
            return new(405, """{"detail":"Method Not Allowed"}""", "method_not_allowed");
        }

        var gate = inFlight.GetOrAdd(step.Name, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return Error(429, "busy");
        }

        try
        {
            return await RelayAsync(request, step, relay, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<OperatorResponse> RelayAsync(HttpRequest request, IOperatorStep step, OperatorOptions relay, CancellationToken cancellationToken)
    {
        if (await ReadBoundedAsync(request.Body, cancellationToken).ConfigureAwait(false) is not { } body)
        {
            return Error(413, "request_too_large");
        }

        try
        {
            if (request.Headers["X-Tempo-Approval"].FirstOrDefault() is not { Length: > 0 } approvalToken)
            {
                return Error(401, "approval_invalid");
            }

            var policy = new ApprovalPolicy(step.Audience, relay.RepositoryId, relay.RepositoryOwnerId, step.Environment);
            var approval = await verify(approvalToken, policy, cancellationToken).ConfigureAwait(false);
            var authorization = request.Headers.Authorization.FirstOrDefault() ?? "";
            var token = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization["Bearer ".Length..] : "";
            if (!DataPlaneToken.Matches(token, step.Resource, relay.TenantId, step.PrincipalId))
            {
                return Error(401, "token_mismatch");
            }

            if (Parse(body) is not { } input)
            {
                return Error(400, "invalid_request");
            }

            var run = await step.PrepareAsync(input, DataPlaneToken.Credential(token), cancellationToken).ConfigureAwait(false);
            if (!await claim(approval, cancellationToken).ConfigureAwait(false))
            {
                return Error(409, "approval_replayed");
            }

            var result = await run(cancellationToken).ConfigureAwait(false);
            return new(200, result.ToJsonString());
        }
        catch (RejectedRequestException rejection)
        {
            return Error(rejection.Status, rejection.Code);
        }
        catch (RequestFailedException failure) when (failure.Status is 401 or 403 or 404)
        {
            return Error(403, "access_denied");
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            // The exception may carry provider or token detail: never logged.
            return Error(500, "operator_step_failed");
        }
    }

    private static JsonObject? Parse(byte[] body)
    {
        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxBodyBytes + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            length += read;
        }

        return length > MaxBodyBytes ? null : buffer[..length];
    }

    private static OperatorResponse Error(int status, string code) => new(status, new JsonObject { ["error"] = code }.ToJsonString(), code);
}
