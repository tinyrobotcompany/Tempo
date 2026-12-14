using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Azure.Data.Tables;
using Tempo.Certificates.Architecture;

[assembly: AssemblyFixture(typeof(Tempo.Certificates.Infrastructure.Tests.Azurite))]

namespace Tempo.Certificates.Infrastructure.Tests;

/// <summary>
/// One Azurite Table emulator per test assembly: the locked dev dependency from
/// backend/package.json (installed by scripts/test-backend.sh), on a free
/// loopback port, in memory, without telemetry, with a random account key.
/// This checks the real SDK's batches, ETags and typed filters; it is not
/// evidence of Azure's server behaviour.
/// </summary>
public sealed class Azurite : IAsyncLifetime
{
    private const string Account = "tempotest";

    private Process? process;
    private string? workspace;

    public TableServiceClient Service { get; private set; } = null!;

    /// <summary>A new, empty table with a unique name.</summary>
    public async Task<TableClient> TableAsync()
    {
        var table = Service.GetTableClient("t" + Guid.NewGuid().ToString("N")[..20]);
        await table.CreateAsync();
        return table;
    }

    public async ValueTask InitializeAsync()
    {
        var main = Path.Combine(ArchitectureRules.BackendRoot(), "node_modules", "azurite", "dist", "src", "table", "main.js");
        if (!File.Exists(main))
        {
            throw new InvalidOperationException("Azurite is not installed. Run: bash scripts/test-backend.sh");
        }

        var port = FreePort();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var start = new ProcessStartInfo("node") { UseShellExecute = false, WorkingDirectory = workspace = Workspace(port) };
        foreach (var argument in new[]
        {
            main, "--tableHost", "127.0.0.1", "--tablePort", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--inMemoryPersistence", "--disableTelemetry", "--silent", "--skipApiVersionCheck",
        })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["AZURITE_ACCOUNTS"] = Account + ":" + key;
        process = Process.Start(start) ?? throw new InvalidOperationException("Azurite did not start.");
        await WaitForPortAsync(port);
        Service = new TableServiceClient(
            new Uri("http://127.0.0.1:" + port + "/" + Account),
            new TableSharedKeyCredential(Account, key),
            new TableClientOptions { Retry = { MaxRetries = 0 } });
    }

    public ValueTask DisposeAsync()
    {
        if (process is { HasExited: false })
        {
            process.Kill(entireProcessTree: true);
        }

        process?.Dispose();
        if (workspace is not null && Directory.Exists(workspace))
        {
            Directory.Delete(workspace, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    // Azurite keeps no data (in memory); it runs from a directory under the git-ignored build-host/.
    private static string Workspace(int port) =>
        Directory.CreateDirectory(Path.Combine(ArchitectureRules.BackendRoot(), "..", "build-host", "azurite", port.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task WaitForPortAsync(int port)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (process!.HasExited)
            {
                throw new InvalidOperationException("Azurite exited during start-up.");
            }

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100);
            }
        }

        throw new TimeoutException("Azurite did not open its port within 10 seconds.");
    }
}
