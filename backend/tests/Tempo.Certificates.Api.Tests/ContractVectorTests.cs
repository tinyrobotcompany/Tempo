using System.Text;
using System.Text.Json.Nodes;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Tempo.Certificates.Application;
using Tempo.Certificates.Domain;
using Tempo.Certificates.Infrastructure;
using Tempo.Certificates.Infrastructure.Tests;

namespace Tempo.Certificates.Api.Tests;

/// <summary>
/// The cross-implementation contract (design 4.3): every vector in
/// <c>tests/contract/v1/vectors.json</c> runs through the real function class,
/// endpoint, request handler and <c>TableDeviceStore</c> on Azurite. Each
/// expected value was transcribed from the Python service's protocol.py,
/// service.py and app.py.
/// </summary>
public sealed class ContractVectorTests(Azurite azurite)
{
    private static readonly string[] ContractHeaders = ["Cache-Control", "Retry-After", "Allow"];

    // The generator escaped bodies as Python's json.dumps does: no escaping of + or /.
    private static readonly System.Text.Json.JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonObject Vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "contract", "v1", "vectors.json")))!.AsObject();

    public static TheoryData<string> Cases => [.. Vectors["cases"]!.AsArray().Select(item => (string)item!["name"]!)];

    [Fact]
    public void The_vectors_cover_the_whole_contract_with_unique_names()
    {
        var names = Cases.Select(row => row.Data).ToList();

        Assert.True(names.Count >= 80, "Expected at least 80 vectors, found " + names.Count + ".");
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain("PRIVATE KEY", Vectors.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Every_vector_holds(string name)
    {
        var vector = Vectors["cases"]!.AsArray().Single(item => (string)item!["name"]! == name)!.AsObject();
        var device = Vectors["device"]!.AsObject();
        var id = (string)device["id"]!;
        var state = await azurite.TableAsync();
        var registry = await azurite.TableAsync();
        await registry.AddEntityAsync(Registration(device, vector["registry"]?.AsObject()), Token);
        foreach (var row in vector["state"]?.AsArray() ?? [])
        {
            await state.AddEntityAsync(Entity(id, row!.AsObject()), Token);
        }

        var clock = new Clock();
        var handler = new DeviceRequestHandler(new TableDeviceStore(state, registry, NullLogger.Instance), (string)Vectors["suffix"]!, clock, NullLogger.Instance);
        var functions = new DeviceFunctions(new DeviceEndpoint(new AdmissionGate(clock).Accept, handler.HandleAsync));

        var number = 0;
        foreach (var step in vector["steps"]!.AsArray())
        {
            number++;
            clock.Now = (long)step!["clock"]!;
            var (status, body, headers) = await SendAsync(functions, step.AsObject());
            var expect = step["expect"]!.AsObject();
            Assert.True((int)expect["status"]! == status, $"step {number}: status {status}, body {body}");
            Assert.Equal((string)expect["body"]!, body);
            foreach (var header in ContractHeaders)
            {
                Assert.True((string?)expect["headers"]![header] == headers.GetValueOrDefault(header), $"step {number}: header {header} is '{headers.GetValueOrDefault(header)}'");
            }
        }

        foreach (var expected in vector["rows"]?.AsArray() ?? [])
        {
            var stored = (await state.GetEntityAsync<TableEntity>(id, (string)expected!["RowKey"]!, cancellationToken: Token)).Value;
            foreach (var (property, value) in expected["properties"]!.AsObject())
            {
                Assert.True(stored.ContainsKey(property), $"{expected["RowKey"]}.{property} is missing");
                Assert.Equal(Value(value!), stored[property]);
            }

            foreach (var absent in expected["absent"]?.AsArray() ?? [])
            {
                Assert.False(stored.ContainsKey((string)absent!), $"{expected["RowKey"]}.{absent} must be absent");
            }
        }

        if (vector["nonce_rows"] is { } nonces)
        {
            var rows = await state.QueryAsync<TableEntity>(entity => entity.PartitionKey == id, cancellationToken: Token).ToListAsync(Token);
            Assert.Equal((int)nonces, rows.Count(row => row.RowKey.StartsWith("nonce-", StringComparison.Ordinal)));
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(int Status, string Body, Dictionary<string, string> Headers)> SendAsync(DeviceFunctions functions, JsonObject step)
    {
        var context = new DefaultHttpContext();
        var request = context.Request;
        request.Method = (string)step["method"]!;
        request.Path = (string)step["path"]!;
        if (step["content_type"] is { } contentType)
        {
            request.ContentType = (string)contentType!;
        }

        foreach (var (name, value) in step["headers"]!.AsObject())
        {
            request.Headers[name] = (string)value!;
        }

        request.Body = new MemoryStream(step["body_base64"] is { } encoded ? Convert.FromBase64String((string)encoded!) : Encoding.UTF8.GetBytes(Resolve((string)step["body"]!, escaped: true)));
        context.Response.Body = new MemoryStream();

        IActionResult result = request.Path.Value switch
        {
            "/v1/device" => await functions.Device(request),
            "/health" => functions.Health(request),
            _ => await functions.Fallback(request),
        };
        await result.ExecuteResultAsync(new ActionContext { HttpContext = context });

        var headers = ContractHeaders.Where(context.Response.Headers.ContainsKey).ToDictionary(header => header, header => context.Response.Headers[header].ToString());
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()), headers);
    }

    /// <summary>The CSRs are shared once at the top of the file; bodies carry them JSON-escaped.</summary>
    private static string Resolve(string text, bool escaped)
    {
        foreach (var (name, csr) in Vectors["csrs"]!.AsObject())
        {
            var value = (string)csr!;
            text = text.Replace("${" + name + "}", escaped ? JsonValue.Create(value).ToJsonString(Relaxed)[1..^1] : value, StringComparison.Ordinal);
        }

        return text;
    }

    private static TableEntity Registration(JsonObject device, JsonObject? overrides) => new((string)device["id"]!, "identity")
    {
        ["public_key"] = (string)device["public_key"]!,
        ["hostname"] = (string?)overrides?["hostname"] ?? (string)device["hostname"]!,
        ["enabled"] = (bool?)overrides?["enabled"] ?? true,
        ["serial"] = "VECTOR",
        ["registered_at"] = 1_800_000_000,
    };

    private static TableEntity Entity(string id, JsonObject row)
    {
        var entity = new TableEntity(id, (string)row["RowKey"]!);
        foreach (var (property, value) in row["properties"]!.AsObject())
        {
            entity[property] = Value(value!);
        }

        return entity;
    }

    /// <summary>A vector value as the table holds it: integers as Int32 when they fit, as Python writes them.</summary>
    private static object Value(JsonNode value) => value.GetValueKind() switch
    {
        System.Text.Json.JsonValueKind.String => Resolve((string)value!, escaped: false),
        System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => (bool)value,
        _ => (long)value is var number && number is >= int.MinValue and <= int.MaxValue ? (object)(int)number : number,
    };

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }
}
