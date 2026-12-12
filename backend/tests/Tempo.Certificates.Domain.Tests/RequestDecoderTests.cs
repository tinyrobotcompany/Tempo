using System.Numerics;
using System.Text;
using Tempo.Certificates.Domain.Json;

namespace Tempo.Certificates.Domain.Tests;

public sealed class RequestDecoderTests
{
    private static readonly string Id = new('a', 32);
    private static readonly string Nonce = new('b', 64);

    [Fact]
    public void Certificate_request_exposes_its_fields()
    {
        var body = $$"""{"device_id":"{{Id}}","action":"certificate","nonce":"{{Nonce}}","issued_at":1800000000,"csr":"pem"}""";

        var request = RequestDecoder.Decode(Encoding.UTF8.GetBytes(body));

        Assert.Equal(Id, request.DeviceId);
        Assert.Equal(DeviceAction.Certificate, request.Action);
        Assert.Equal(Nonce, request.Nonce);
        Assert.Equal(new BigInteger(1800000000), request.IssuedAt);
        Assert.Equal("pem", Assert.IsType<JsonString>(request.Csr).Value);
        Assert.Null(request.Address);
    }

    [Fact]
    public void Address_request_exposes_the_address_value()
    {
        var body = $$"""{"address":"10.0.0.1","device_id":"{{Id}}","action":"address","nonce":"{{Nonce}}","issued_at":1}""";

        var request = RequestDecoder.Decode(Encoding.UTF8.GetBytes(body));

        Assert.Equal(DeviceAction.Address, request.Action);
        Assert.Equal("10.0.0.1", Assert.IsType<JsonString>(request.Address).Value);
        Assert.Null(request.Csr);
    }

    [Fact]
    public void Protocol_constants_match_the_wire_contract()
    {
        Assert.Equal("TEMPO-DEVICE-V1\nPOST\n/v1/device\n", Encoding.ASCII.GetString(DeviceProtocol.SignatureContext));
        Assert.Equal(6144, DeviceProtocol.MaxBodyBytes);
        Assert.Equal(300, DeviceProtocol.MaxClockSkewSeconds);
    }

    [Fact]
    public void Rejections_default_to_bad_request()
    {
        var rejected = new RejectedRequestException("invalid_json");

        Assert.Equal("invalid_json", rejected.Code);
        Assert.Equal(400, rejected.Status);
        Assert.Equal("invalid_json", rejected.Message);
    }
}
