using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace Tempo.Certificates.Infrastructure.Tests;

/// <summary>
/// The Spaceship DNS records API for one zone: GET pages sorted by name, PUT
/// adds items, DELETE removes records matching every given field. Records every
/// call. <see cref="Snapshots"/> replaces the zone for successive GET lookups.
/// </summary>
internal sealed class FakeSpaceship : HttpMessageHandler
{
    public List<JsonObject> Records { get; } = [];

    public List<(string Method, string Query, string? Body, string? Key, string? Secret)> Calls { get; } = [];

    /// <summary>Answers every request with this status and no body.</summary>
    public HttpStatusCode? Status { get; set; }

    /// <summary>When set, the zone a GET sees is the next snapshot (one per records lookup, by skip=0).</summary>
    public Queue<List<JsonObject>>? Snapshots { get; set; }

    /// <summary>When set, replaces the GET reply for a given skip.</summary>
    public Func<int, JsonObject>? Pages { get; set; }

    public IEnumerable<string> Methods => Calls.Select(call => call.Method);

    public IEnumerable<string> Mutations => Methods.Where(method => method != "GET");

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
        Assert.Equal("https://spaceship.dev/api/v1/dns/records/tinyrobotcompany.io", request.RequestUri!.GetLeftPart(UriPartial.Path));
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Add((request.Method.Method, request.RequestUri.Query, body,
            request.Headers.TryGetValues("X-API-Key", out var key) ? key.Single() : null,
            request.Headers.TryGetValues("X-API-Secret", out var secret) ? secret.Single() : null));
        if (Status is { } status)
        {
            return new HttpResponseMessage(status);
        }

        switch (request.Method.Method)
        {
            case "GET":
                var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
                Assert.Equal("name", query["orderBy"]);
                var skip = int.Parse(query["skip"]!, System.Globalization.CultureInfo.InvariantCulture);
                var take = int.Parse(query["take"]!, System.Globalization.CultureInfo.InvariantCulture);
                if (Pages is not null)
                {
                    return Json(Pages(skip));
                }

                if (skip == 0 && Snapshots is { Count: > 0 })
                {
                    Records.Clear();
                    Records.AddRange(Snapshots.Dequeue());
                }

                var sorted = Records.OrderBy(record => record["name"]!.GetValue<string>().ToLowerInvariant(), StringComparer.Ordinal).ToList();
                return Json(new JsonObject
                {
                    ["total"] = sorted.Count,
                    ["items"] = new JsonArray([.. sorted.Skip(skip).Take(take).Select(record => record.DeepClone())]),
                });
            case "PUT":
                foreach (var item in JsonNode.Parse(body!)!["items"]!.AsArray())
                {
                    Records.Add(item!.AsObject().DeepClone().AsObject());
                }

                return new HttpResponseMessage(HttpStatusCode.NoContent);
            default:
                foreach (var old in JsonNode.Parse(body!)!.AsArray())
                {
                    Records.RemoveAll(record => old!.AsObject().All(field => JsonNode.DeepEquals(record[field.Key], field.Value)));
                }

                return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private static HttpResponseMessage Json(JsonObject body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
