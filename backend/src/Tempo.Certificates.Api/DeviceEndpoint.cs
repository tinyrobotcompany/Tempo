using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Api;

/// <summary>The contract surface of a reply: status, body bytes and the contract headers (design 4.2).</summary>
public sealed record ContractResponse(int Status, byte[] Body, IReadOnlyList<(string Name, string Value)> Headers);

/// <summary>Writes a <see cref="ContractResponse"/> with <c>Content-Type: application/json</c> exactly.</summary>
public sealed class ContractResult(ContractResponse response) : IActionResult
{
    public ContractResponse Response { get; } = response;

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext.Response;
        http.StatusCode = Response.Status;
        http.ContentType = "application/json";
        http.ContentLength = Response.Body.Length;
        foreach (var (name, value) in Response.Headers)
        {
            http.Headers[name] = value;
        }

        await http.Body.WriteAsync(Response.Body, context.HttpContext.RequestAborted).ConfigureAwait(false);
    }
}

/// <summary>
/// Port of app.py's routes, byte for byte: admission first, then the exact
/// JSON content type, then a streamed body bounded at 6,144 bytes, then the
/// handler. Failures other than a contract rejection never reveal detail.
/// </summary>
public sealed class DeviceEndpoint(Func<bool> admit, Func<ReadOnlyMemory<byte>, string, CancellationToken, Task<DeviceReply>> handle)
{
    private static readonly JsonWriterOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly (string, string)[] ContractHeaders = [("Cache-Control", "no-store"), ("Retry-After", "30")];

    public static ContractResponse NotFound { get; } = Detail(404, "Not Found");

    // Starlette names the route's only method in Allow.
    private static ContractResponse PostOnly { get; } = Detail(405, "Method Not Allowed", ("Allow", "POST"));

    private static ContractResponse GetOnly { get; } = Detail(405, "Method Not Allowed", ("Allow", "GET"));

    public static ContractResponse Health(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) ? new(200, Write(writer => writer.WriteString("status", "ok")), []) : GetOnly;

    public async Task<ContractResponse> DeviceAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsPost(request.Method))
        {
            return PostOnly;
        }

        if (!admit())
        {
            return Error(429, "slow_down", [("Retry-After", "30")]);
        }

        if ((request.Headers.ContentType.FirstOrDefault() ?? "").Split(';')[0] != "application/json")
        {
            return Error(415, "json_required", []);
        }

        if (await ReadBoundedAsync(request.Body, cancellationToken).ConfigureAwait(false) is not { } body)
        {
            return Error(413, "request_too_large", []);
        }

        // Present wins even when empty; a repeated header uses its first value.
        var signature = request.Headers.TryGetValue("X-Device-Signature", out var device) ? device.FirstOrDefault()
            : request.Headers.TryGetValue("X-Tempo-Signature", out var tempo) ? tempo.FirstOrDefault()
            : null;
        try
        {
            var reply = await handle(body, signature ?? "", cancellationToken).ConfigureAwait(false);
            return new(reply.Status, Serialize(reply.Body), ContractHeaders);
        }
        catch (RejectedRequestException rejection)
        {
            return Error(rejection.Status, rejection.Code, ContractHeaders);
        }
        catch (Exception exception) when (Failures.Caught(exception, cancellationToken))
        {
            return Error(503, "service_unavailable", [("Retry-After", "60")]);
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[DeviceProtocol.MaxBodyBytes + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            length += read;
        }

        return length > DeviceProtocol.MaxBodyBytes ? null : buffer[..length];
    }

    private static byte[] Serialize(DeviceReplyBody body) => Write(writer =>
    {
        switch (body)
        {
            case JobAccepted accepted:
                writer.WriteString("state", accepted.State);
                writer.WriteNumber("retry_after", accepted.RetryAfter);
                break;
            case DeviceStatus status:
                writer.WriteString("hostname", status.Hostname);
                writer.WriteString("state", status.State);
                writer.WriteString("certificate", status.Certificate);
                writer.WriteNumber("renew_after", status.RenewAfter);
                writer.WriteNumber("expires_at", status.ExpiresAt);
                writer.WriteString("address", status.Address);
                writer.WriteString("dns_state", status.DnsState);
                writer.WriteString("error", status.Error);
                writer.WriteNumber("retry_after", status.RetryAfter);
                break;
            default:
                throw new InvalidOperationException("Unknown reply body.");
        }
    });

    private static ContractResponse Error(int status, string code, (string, string)[] headers) =>
        new(status, Write(writer => writer.WriteString("error", code)), headers);

    private static ContractResponse Detail(int status, string detail, params (string Name, string Value)[] headers) =>
        new(status, Write(writer => writer.WriteString("detail", detail)), headers);

    private static byte[] Write(Action<Utf8JsonWriter> properties)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Json))
        {
            writer.WriteStartObject();
            properties(writer);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }
}
