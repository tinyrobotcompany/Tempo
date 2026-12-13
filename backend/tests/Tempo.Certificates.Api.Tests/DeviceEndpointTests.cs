using System.Text;
using Microsoft.AspNetCore.Http;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;

namespace Tempo.Certificates.Api.Tests;

public sealed class DeviceEndpointTests
{
    private const string Pem = "-----BEGIN CERTIFICATE-----\nMIIB+/=\n-----END CERTIFICATE-----\n";

    private readonly List<(string Body, string Signature)> calls = [];
    private Func<DeviceReply> reply = () => new DeviceReply(202, new JobAccepted("pending", 30));
    private bool admitted = true;

    [Fact]
    public async Task A_status_reply_is_exact_json_in_python_key_order()
    {
        reply = () => new DeviceReply(200, new DeviceStatus("d-a.tempo", "ready", Pem, 1800003600, 1800007200, "192.168.1.2", "idle", "", 30));

        var response = await Send("{}");

        Assert.Equal(200, response.Status);
        Assert.Equal(
            "{\"hostname\":\"d-a.tempo\",\"state\":\"ready\",\"certificate\":\"-----BEGIN CERTIFICATE-----\\nMIIB+/=\\n-----END CERTIFICATE-----\\n\",\"renew_after\":1800003600,\"expires_at\":1800007200,\"address\":\"192.168.1.2\",\"dns_state\":\"idle\",\"error\":\"\",\"retry_after\":30}",
            response.Text);
        Assert.Equal([("Cache-Control", "no-store"), ("Retry-After", "30")], response.Headers);
    }

    [Fact]
    public async Task An_accepted_job_is_202_with_state_then_retry_after()
    {
        var response = await Send("{\"x\":1}");

        Assert.Equal((202, "{\"state\":\"pending\",\"retry_after\":30}"), (response.Status, response.Text));
        Assert.Equal(("{\"x\":1}", ""), Assert.Single(calls));
    }

    [Fact]
    public async Task Admission_is_checked_first()
    {
        admitted = false;

        var response = await Send("{}", contentType: "text/plain");

        Assert.Equal((429, "{\"error\":\"slow_down\"}"), (response.Status, response.Text));
        Assert.Equal([("Retry-After", "30")], response.Headers);
        Assert.Empty(calls);
    }

    [Fact]
    [Trait("python", "test_backend_guards.py::test_unsigned_requests_are_bounded_before_storage")]
    public async Task Unsigned_floods_are_bounded_by_the_gate_before_storage()
    {
        var gate = new AdmissionGate(new FrozenTime());
        var endpoint = new DeviceEndpoint(gate.Accept, (body, signature, _) =>
        {
            calls.Add((Encoding.UTF8.GetString(body.Span), signature));
            return Task.FromResult(reply());
        });

        var statuses = new List<int>();
        for (var index = 0; index < 100; index++)
        {
            statuses.Add((await endpoint.DeviceAsync(Request("POST", "{}", "application/json"), Token)).Status);
        }

        Assert.Contains(429, statuses);
        Assert.True(calls.Count <= 60);
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/json ")]
    [InlineData("Application/JSON")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Only_exactly_application_json_before_a_semicolon_is_accepted(string? contentType)
    {
        var response = await Send("{}", contentType: contentType);

        Assert.Equal((415, "{\"error\":\"json_required\"}"), (response.Status, response.Text));
        Assert.Empty(response.Headers);
    }

    [Fact]
    public async Task Parameters_after_the_media_type_are_ignored()
    {
        var response = await Send("{}", contentType: "application/json; charset=utf-8");

        Assert.Equal(202, response.Status);
    }

    [Fact]
    [Trait("python", "test_service.py::test_api_limits_and_error_redaction")]
    public async Task A_body_over_6144_bytes_is_refused_without_calling_the_handler()
    {
        Assert.Equal(202, (await Send(new string(' ', DeviceProtocol.MaxBodyBytes))).Status);

        var response = await Send(new string(' ', DeviceProtocol.MaxBodyBytes + 1));

        Assert.Equal((413, "{\"error\":\"request_too_large\"}"), (response.Status, response.Text));
        Assert.Empty(response.Headers);
        Assert.Single(calls);
    }

    [Theory]
    [InlineData("device", "tempo", "device")]
    [InlineData("", "tempo", "")]
    [InlineData(null, "tempo", "tempo")]
    [InlineData(null, null, "")]
    public async Task The_device_signature_header_wins_even_when_empty(string? device, string? tempo, string expected)
    {
        await Send("{}", device: device, tempo: tempo);

        Assert.Equal(expected, Assert.Single(calls).Signature);
    }

    [Fact]
    public async Task A_repeated_signature_header_uses_its_first_value()
    {
        await Send("{}", device: "first,second", repeat: true);

        Assert.Equal("first", Assert.Single(calls).Signature);
    }

    [Fact]
    public async Task A_rejection_is_its_code_and_status_with_contract_headers()
    {
        reply = () => throw new RejectedRequestException("invalid_signature", 401);

        var response = await Send("{}");

        Assert.Equal((401, "{\"error\":\"invalid_signature\"}"), (response.Status, response.Text));
        Assert.Equal([("Cache-Control", "no-store"), ("Retry-After", "30")], response.Headers);
    }

    [Fact]
    [Trait("python", "test_service.py::test_api_limits_and_error_redaction")]
    public async Task Any_other_failure_is_503_with_a_60_second_retry()
    {
        reply = () => throw new InvalidOperationException("secret provider detail");

        var response = await Send("{}");

        Assert.Equal((503, "{\"error\":\"service_unavailable\"}"), (response.Status, response.Text));
        Assert.Equal([("Retry-After", "60")], response.Headers);
    }

    [Fact]
    public async Task Other_methods_are_405_and_health_is_ok()
    {
        var endpoint = Endpoint();
        var wrong = await endpoint.DeviceAsync(Request("GET", "", "application/json"), Token);
        var health = DeviceEndpoint.Health(Request("GET", "", null));
        var healthPost = DeviceEndpoint.Health(Request("POST", "", null));

        Assert.Equal((405, "{\"detail\":\"Method Not Allowed\"}"), (wrong.Status, Encoding.UTF8.GetString(wrong.Body)));
        Assert.Equal((200, "{\"status\":\"ok\"}"), (health.Status, Encoding.UTF8.GetString(health.Body)));
        Assert.Equal(405, healthPost.Status);
        Assert.Equal((404, "{\"detail\":\"Not Found\"}"), (DeviceEndpoint.NotFound.Status, Encoding.UTF8.GetString(DeviceEndpoint.NotFound.Body)));
    }

    [Fact]
    public async Task A_response_is_written_with_exactly_its_status_headers_and_bytes()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var response = new ContractResponse(429, "{\"error\":\"slow_down\"}"u8.ToArray(), [("Retry-After", "30")]);

        await new ContractResult(response).ExecuteResultAsync(new Microsoft.AspNetCore.Mvc.ActionContext { HttpContext = context });

        Assert.Equal(429, context.Response.StatusCode);
        Assert.Equal("application/json", context.Response.ContentType);
        Assert.Equal("30", context.Response.Headers.RetryAfter.ToString());
        Assert.Equal(response.Body, ((MemoryStream)context.Response.Body).ToArray());
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private DeviceEndpoint Endpoint() => new(
        () => admitted,
        (body, signature, _) =>
        {
            calls.Add((Encoding.UTF8.GetString(body.Span), signature));
            return Task.FromResult(reply());
        });

    private async Task<(int Status, string Text, List<(string, string)> Headers)> Send(
        string body,
        string? contentType = "application/json",
        string? device = null,
        string? tempo = null,
        bool repeat = false)
    {
        var request = Request("POST", body, contentType);
        if (device is not null)
        {
            request.Headers["X-Device-Signature"] = repeat ? new Microsoft.Extensions.Primitives.StringValues(device.Split(',')) : device;
        }

        if (tempo is not null)
        {
            request.Headers["X-Tempo-Signature"] = tempo;
        }

        var response = await Endpoint().DeviceAsync(request, Token);
        return (response.Status, Encoding.UTF8.GetString(response.Body), [.. response.Headers]);
    }

    private sealed class FrozenTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(0);

        public override long GetTimestamp() => 0;
    }

    private static HttpRequest Request(string method, string body, string? contentType)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        if (contentType is not null)
        {
            context.Request.Headers.ContentType = contentType;
        }

        return context.Request;
    }
}
