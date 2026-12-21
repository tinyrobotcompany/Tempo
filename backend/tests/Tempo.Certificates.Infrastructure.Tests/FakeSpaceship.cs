using System.Net;
using System.Text.Json.Nodes;

namespace Tempo.Certificates.Infrastructure.Tests;

/// <summary>
/// The Spaceship DNS records API for one zone: PUT adds items, matching an
/// identical existing record instead of adding a copy (docs.spaceship.dev: "Add
/// custom DNS resource records or update TTL. Records are matched using
/// case-insensitive comparison"), DELETE removes
/// records matching every given field and answers 404 when none matched.
/// Records every call. The provider never lists the zone, so a GET fails the test.
/// </summary>
internal sealed class FakeSpaceship : HttpMessageHandler
{
    public List<JsonObject> Records { get; } = [];

    public List<(string Method, string? Body, string? Key, string? Secret)> Calls { get; } = [];

    /// <summary>Answers every request with this status and no body.</summary>
    public HttpStatusCode? Status { get; set; }

    /// <summary>When set, answers every DELETE with this status and no body.</summary>
    public HttpStatusCode? DeleteStatus { get; set; }

    public IEnumerable<string> Methods => Calls.Select(call => call.Method);

    public static JsonObject Record(string name, string type, string? address = null)
    {
        var record = new JsonObject { ["name"] = name, ["type"] = type };
        if (address is not null)
        {
            record["address"] = address;
        }

        return record;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("https://spaceship.dev/api/v1/dns/records/tinyrobotcompany.io", request.RequestUri!.ToString());
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Add((request.Method.Method, body,
            request.Headers.TryGetValues("X-API-Key", out var key) ? key.Single() : null,
            request.Headers.TryGetValues("X-API-Secret", out var secret) ? secret.Single() : null));
        if (Status is { } status)
        {
            return new HttpResponseMessage(status);
        }

        switch (request.Method.Method)
        {
            case "PUT":
                foreach (var item in JsonNode.Parse(body!)!["items"]!.AsArray())
                {
                    var added = item!.AsObject().DeepClone().AsObject();
                    added.Remove("ttl");
                    if (!Records.Any(record => JsonNode.DeepEquals(record, added)))
                    {
                        Records.Add(added);
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case "DELETE":
                if (DeleteStatus is { } deleteStatus)
                {
                    return new HttpResponseMessage(deleteStatus);
                }

                var removed = 0;
                foreach (var old in JsonNode.Parse(body!)!.AsArray())
                {
                    removed += Records.RemoveAll(record => old!.AsObject().All(field => JsonNode.DeepEquals(record[field.Key], field.Value)));
                }

                return new HttpResponseMessage(removed > 0 ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
            default:
                Assert.Fail($"The provider must not call {request.Method} on the zone.");
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }
    }
}
