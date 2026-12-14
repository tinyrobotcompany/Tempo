using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Azure.Data.Tables;
using Azure.Storage;
using Azure.Storage.Blobs;
using Tempo.Certificates.Architecture;

[assembly: AssemblyFixture(typeof(Tempo.Certificates.Infrastructure.Tests.Azurite))]

namespace Tempo.Certificates.Infrastructure.Tests;

/// <summary>
/// One Azurite Table and one Blob emulator for the test run: the locked dev
/// dependency from backend/package.json (installed by scripts/test-backend.sh),
/// on free loopback ports, in memory, without telemetry, with a random account
/// key. This checks the real SDKs' batches, ETags, conditions and typed filters;
/// it is not evidence of Azure's server behaviour.
/// </summary>
public sealed class Azurite : IAsyncLifetime
{
    private const string Account = "tempotest";

    private readonly List<Process> processes = [];
    private readonly string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
    private string? workspace;

    public TableServiceClient Service { get; private set; } = null!;

    public BlobServiceClient Blobs { get; private set; } = null!;

    /// <summary>A new, empty table with a unique name.</summary>
    public async Task<TableClient> TableAsync()
    {
        var table = Service.GetTableClient("t" + Guid.NewGuid().ToString("N")[..20]);
        await table.CreateAsync();
        return table;
    }

    /// <summary>A new, empty blob container with a unique name.</summary>
    public async Task<BlobContainerClient> ContainerAsync()
    {
        var container = Blobs.GetBlobContainerClient("c" + Guid.NewGuid().ToString("N")[..20]);
        await container.CreateAsync();
        return container;
    }

    public async ValueTask InitializeAsync()
    {
        var tablePort = await StartAsync("table");
        var blobPort = await StartAsync("blob");
        Service = new TableServiceClient(
            new Uri("http://127.0.0.1:" + tablePort + "/" + Account),
            new TableSharedKeyCredential(Account, key),
            new TableClientOptions { Retry = { MaxRetries = 0 } });
        Blobs = new BlobServiceClient(
            new Uri("http://127.0.0.1:" + blobPort + "/" + Account),
            new StorageSharedKeyCredential(Account, key),
            new BlobClientOptions { Retry = { MaxRetries = 0 } });
    }

    public ValueTask DisposeAsync()
    {
        foreach (var process in processes)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.Dispose();
        }

        if (workspace is not null && Directory.Exists(workspace))
        {
            Directory.Delete(workspace, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    private async Task<int> StartAsync(string service)
    {
        var main = Path.Combine(ArchitectureRules.BackendRoot(), "node_modules", "azurite", "dist", "src", service, "main.js");
        if (!File.Exists(main))
        {
            throw new InvalidOperationException("Azurite is not installed. Run: bash scripts/test-backend.sh");
        }

        var port = FreePort();
        workspace ??= Workspace(port);
        var location = Directory.CreateDirectory(Path.Combine(workspace, service)).FullName;
        var start = new ProcessStartInfo("node") { UseShellExecute = false, WorkingDirectory = location };
        foreach (var argument in new[]
        {
            main, "--" + service + "Host", "127.0.0.1", "--" + service + "Port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--inMemoryPersistence", "--disableTelemetry", "--silent", "--skipApiVersionCheck",
        })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["AZURITE_ACCOUNTS"] = Account + ":" + key;
        var process = Process.Start(start) ?? throw new InvalidOperationException("Azurite did not start.");
        processes.Add(process);
        await WaitForPortAsync(process, port);
        return port;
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

    private static async Task WaitForPortAsync(Process process, int port)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (process.HasExited)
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
