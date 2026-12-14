using System.Text;
using System.Text.Json.Nodes;
using Azure.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Tempo.Certificates.Domain;
using Tempo.Certificates.Infrastructure;

namespace Tempo.Certificates.Worker.Tests;

public sealed class OperatorEndpointTests
{
    private const string Host = "func-tempo-worker.azurewebsites.net";
    private const string Approval = "approval.token.value";
    private static readonly string Bearer = Jwt(new JsonObject { ["aud"] = "https://storage.azure.com", ["tid"] = "tenant", ["oid"] = "factory", ["exp"] = 1_800_000_600 });

    private readonly List<string> calls = [];
    private readonly Logs logs = new();
    private readonly FakeStep step;
    private Func<Approval> verify = () => new Approval("jti-1", 1_800_000_300);
    private bool claimed = true;
    private bool unconfigured;

    public OperatorEndpointTests() => step = new FakeStep(calls);

    [Fact]
    public async Task An_approved_request_is_verified_checked_claimed_then_run_in_that_order()
    {
        var response = await Send();

        Assert.Equal((200, """{"hostname":"d-1.tempo"}"""), response);
        Assert.Equal(["verify tempo-operator-factory", "prepare TEMPO-0001", "claim jti-1", "run"], calls);
        Assert.Equal(["operator_step_completed step=factory"], logs.Lines);
        Assert.Equal(Bearer, step.CallerToken);
    }

    [Theory]
    [InlineData("enroll.tempo.tinyrobotcompany.io")]
    [InlineData("")]
    public async Task The_routes_are_not_served_on_any_other_host(string host) =>
        Assert.Equal((404, """{"detail":"Not Found"}"""), await Send(host: host));

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    [InlineData("DELETE")]
    public async Task Only_post_is_allowed(string method)
    {
        Assert.Equal((405, """{"detail":"Method Not Allowed"}"""), await Send(method: method));
        Assert.Equal(["operator_step_failed step=factory error=method_not_allowed"], logs.Lines);
    }

    [Fact]
    public async Task Without_relay_settings_no_route_is_served()
    {
        unconfigured = true;

        Assert.Equal((404, """{"detail":"Not Found"}"""), await Send());
        Assert.Empty(calls);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task A_step_without_its_principal_is_not_served()
    {
        step.Principal = "";

        Assert.Equal((404, """{"detail":"Not Found"}"""), await Send());
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("body", "request_too_large")]
    [InlineData("approval", "approval_invalid")]
    [InlineData("token", "token_mismatch")]
    [InlineData("json", "invalid_request")]
    [InlineData("replay", "approval_replayed")]
    public async Task Every_denial_is_audited_with_its_code_only(string denial, string code)
    {
        claimed = denial != "replay";
        await (denial switch
        {
            "body" => Send(body: new string(' ', 8193)),
            "approval" => Send(approval: null),
            "token" => Send(authorization: null),
            "json" => Send(body: "[]"),
            _ => Send(),
        });

        Assert.Equal(["operator_step_failed step=factory error=" + code], logs.Lines);
    }

    [Fact]
    public async Task A_body_over_8_kb_is_refused_before_any_check()
    {
        Assert.Equal((413, """{"error":"request_too_large"}"""), await Send(body: new string(' ', 8193)));
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task A_missing_approval_is_refused(string? approval)
    {
        Assert.Equal((401, """{"error":"approval_invalid"}"""), await Send(approval: approval));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_rejected_approval_stops_everything()
    {
        verify = () => throw new RejectedRequestException("approval_invalid", 401);

        Assert.Equal((401, """{"error":"approval_invalid"}"""), await Send());
        Assert.Equal(["verify tempo-operator-factory"], calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic abc")]
    [InlineData("Bearer not-a-token")]
    public async Task A_missing_or_mismatched_data_plane_token_is_refused_before_azure(string? authorization)
    {
        Assert.Equal((401, """{"error":"token_mismatch"}"""), await Send(authorization: authorization));
        Assert.DoesNotContain(calls, call => call.StartsWith("prepare", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_token_for_another_principal_is_refused_before_azure()
    {
        var other = "Bearer " + Jwt(new JsonObject { ["aud"] = "https://storage.azure.com", ["tid"] = "tenant", ["oid"] = "restore", ["exp"] = 1 });

        Assert.Equal((401, """{"error":"token_mismatch"}"""), await Send(authorization: other));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    public async Task A_body_that_is_not_a_json_object_is_refused(string body) =>
        Assert.Equal((400, """{"error":"invalid_request"}"""), await Send(body: body));

    [Fact]
    public async Task Invalid_input_is_refused_without_consuming_the_approval()
    {
        step.Rejection = new RejectedRequestException("invalid_public_key");

        Assert.Equal((400, """{"error":"invalid_public_key"}"""), await Send());
        Assert.DoesNotContain("claim jti-1", calls);
    }

    [Fact]
    public async Task A_token_azure_refuses_is_access_denied_without_consuming_the_approval()
    {
        step.Rejection = new Azure.RequestFailedException(403, "forbidden");

        Assert.Equal((403, """{"error":"access_denied"}"""), await Send());
        Assert.DoesNotContain("claim jti-1", calls);
        Assert.Equal(["operator_step_failed step=factory error=access_denied"], logs.Lines);
    }

    [Fact]
    public async Task A_replayed_approval_never_runs_the_step()
    {
        claimed = false;

        Assert.Equal((409, """{"error":"approval_replayed"}"""), await Send());
        Assert.DoesNotContain("run", calls);
    }

    [Fact]
    public async Task A_contract_rejection_from_the_step_keeps_its_code()
    {
        step.RunRejection = new RejectedRequestException("device_already_registered", 409);

        Assert.Equal((409, """{"error":"device_already_registered"}"""), await Send());
        Assert.Equal(["operator_step_failed step=factory error=device_already_registered"], logs.Lines);
    }

    [Fact]
    public async Task Any_other_failure_is_500_and_never_reveals_detail_or_tokens()
    {
        step.RunFailure = new InvalidOperationException("secret detail " + Bearer);

        var response = await Send();

        Assert.Equal((500, """{"error":"operator_step_failed"}"""), response);
        Assert.Equal(["operator_step_failed step=factory error=operator_step_failed"], logs.Lines);
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Bearer, StringComparison.Ordinal) || line.Contains(Approval, StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_request_per_route_is_in_flight_at_a_time()
    {
        var release = new TaskCompletionSource();
        step.Block = release.Task;
        var endpoint = Endpoint();

        var first = endpoint.RunAsync(Request(), step, Token);
        var second = await endpoint.RunAsync(Request(), step, Token);
        release.SetResult();

        Assert.Equal((429, """{"error":"busy"}"""), (second.Status, second.Text));
        Assert.Contains("operator_step_failed step=factory error=busy", logs.Lines);
        Assert.Equal(200, (await first).Status);
        Assert.Equal(200, (await endpoint.RunAsync(Request(), step, Token)).Status);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Jwt(JsonObject claims) =>
        Encode("""{"alg":"RS256"}"""u8.ToArray()) + "." + Encode(Encoding.UTF8.GetBytes(claims.ToJsonString())) + ".c2ln";

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private OperatorEndpoint Endpoint() => new(
        unconfigured ? null : new OperatorOptions(Host, "tenant", "1001", "2002"),
        (token, policy, _) =>
        {
            Assert.Equal(Approval, token);
            Assert.Equal(new ApprovalPolicy("tempo-operator-factory", "1001", "2002", "tempo-factory"), policy);
            calls.Add("verify " + policy.Audience);
            return Task.FromResult(verify());
        },
        (approval, _) =>
        {
            calls.Add("claim " + approval.Id);
            return Task.FromResult(claimed);
        },
        logs);

    private async Task<(int Status, string Text)> Send(
        string? host = Host,
        string method = "POST",
        string body = """{"public_key":"pem","serial":"TEMPO-0001"}""",
        string? approval = Approval,
        string? authorization = "default")
    {
        var response = await Endpoint().RunAsync(Request(host, method, body, approval, authorization), step, Token);
        return (response.Status, response.Text);
    }

    private static HttpRequest Request(
        string? host = Host,
        string method = "POST",
        string body = """{"public_key":"pem","serial":"TEMPO-0001"}""",
        string? approval = Approval,
        string? authorization = "default")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Host = new HostString(host ?? "");
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        if (approval is not null)
        {
            context.Request.Headers["X-Tempo-Approval"] = approval;
        }

        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization == "default" ? "Bearer " + Bearer : authorization;
        }

        return context.Request;
    }

    private sealed class FakeStep(List<string> calls) : IOperatorStep
    {
        public string Name => "factory";

        public string Resource => "https://storage.azure.com";

        public string Principal { get; set; } = "factory";

        public string PrincipalId => Principal;

        public string Audience => "tempo-operator-factory";

        public string Environment => "tempo-factory";

        public Exception? Rejection { get; set; }

        public Exception? RunRejection { get; set; }

        public Exception? RunFailure { get; set; }

        public Task? Block { get; set; }

        public string? CallerToken { get; private set; }

        public async Task<Func<CancellationToken, Task<JsonObject>>> PrepareAsync(JsonObject input, TokenCredential caller, CancellationToken cancellationToken)
        {
            calls.Add("prepare " + (string?)input["serial"]);
            CallerToken = (await caller.GetTokenAsync(new TokenRequestContext([Resource + "/.default"]), cancellationToken)).Token;
            if (Rejection is not null)
            {
                throw Rejection;
            }

            return async _ =>
            {
                calls.Add("run");
                if (Block is not null)
                {
                    await Block;
                    Block = null;
                }

                if (RunRejection is not null)
                {
                    throw RunRejection;
                }

                return RunFailure is not null ? throw RunFailure : new JsonObject { ["hostname"] = "d-1.tempo" };
            };
        }
    }

    private sealed class Logs : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception.Message));
    }
}
