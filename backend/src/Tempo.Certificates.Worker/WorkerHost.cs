using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Hosting;

namespace Tempo.Certificates.Worker;

/// <summary>The worker app's host. <see cref="FunctionsApplication.CreateBuilder(string[])"/>
/// already applies the isolated worker defaults (gRPC client, invocation pipeline,
/// function metadata); a test asserts that against the built host.</summary>
public static class WorkerHost
{
    public static IHost Build(string[] args)
    {
        var builder = FunctionsApplication.CreateBuilder(args);
        // ASP.NET Core integration for the operator relay routes.
        builder.ConfigureFunctionsWebApplication();
        builder.Services.AddWorker(builder.Configuration);
        return builder.Build();
    }
}
