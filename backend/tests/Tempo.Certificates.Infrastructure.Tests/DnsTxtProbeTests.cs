using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class DnsTxtProbeTests : IAsyncDisposable
{
    private const string Name = "_acme-challenge.d-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.tempo.tinyrobotcompany.io";

    private readonly UdpClient server = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource stop = new();
    private Func<string, (byte Code, string[][] Records)> answer = _ => (0, []);

    public DnsTxtProbeTests() => _ = ServeAsync();

    [Fact]
    public async Task A_record_is_found_only_with_the_exact_value_split_or_whole()
    {
        answer = name => name == Name ? (0, [["other"], ["abc", "def"]]) : (3, []);

        Assert.True(await Probe().HasValueAsync(Name, "abcdef", Token));
        Assert.True(await Probe().HasValueAsync(Name, "other", Token));
        Assert.False(await Probe().HasValueAsync(Name, "abc", Token));
    }

    [Fact]
    public async Task A_missing_name_or_a_server_failure_is_not_found_yet()
    {
        Assert.False(await Probe().HasValueAsync(Name, "abcdef", Token));

        answer = _ => (3, []);
        Assert.False(await Probe().HasValueAsync(Name, "abcdef", Token));

        answer = _ => (2, []);
        Assert.False(await Probe().HasValueAsync(Name, "abcdef", Token));
    }

    [Fact]
    public async Task An_unreachable_resolver_is_not_found_yet()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var client = DnsTxtProbe.CreateClient((IPEndPoint)silent.Client.LocalEndPoint!);

        Assert.False(await new DnsTxtProbe(client).HasValueAsync(Name, "abcdef", Token));
    }

    [Fact]
    public void The_default_client_uses_the_system_resolvers_without_a_cache() =>
        Assert.NotEmpty(DnsTxtProbe.CreateClient().NameServers);

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        server.Dispose();
        stop.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private DnsTxtProbe Probe() => new(DnsTxtProbe.CreateClient((IPEndPoint)server.Client.LocalEndPoint!));

    /// <summary>Answers each query with the TXT records <see cref="answer"/> gives (RFC 1035 wire format).</summary>
    private async Task ServeAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var query = await server.ReceiveAsync(stop.Token);
                var (name, end) = Question(query.Buffer);
                var (code, records) = answer(name);
                var reply = new List<byte>(query.Buffer[..end]);
                reply[2] = 0x81;
                reply[3] = (byte)(0x80 | code);
                reply[6] = 0;
                reply[7] = (byte)records.Length;
                reply[10] = reply[11] = 0;
                foreach (var strings in records)
                {
                    var data = strings.SelectMany(text => new[] { (byte)text.Length }.Concat(Encoding.ASCII.GetBytes(text))).ToArray();
                    reply.AddRange([0xC0, 0x0C, 0, 16, 0, 1, 0, 0, 0, 60, (byte)(data.Length >> 8), (byte)data.Length]);
                    reply.AddRange(data);
                }

                await server.SendAsync(reply.ToArray(), query.RemoteEndPoint, stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static (string Name, int End) Question(byte[] packet)
    {
        var labels = new List<string>();
        var index = 12;
        while (packet[index] != 0)
        {
            labels.Add(Encoding.ASCII.GetString(packet, index + 1, packet[index]));
            index += packet[index] + 1;
        }

        return (string.Join('.', labels), index + 5);
    }
}
