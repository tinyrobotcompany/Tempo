using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Tempo.Certificates.Api;

/// <summary>The device-api app's only functions. The device signature is the
/// authentication, so the routes are anonymous; every method reaches the
/// endpoint, which answers 405 itself as FastAPI does.</summary>
public sealed class DeviceFunctions(DeviceEndpoint endpoint)
{
    [Function("Device")]
    public async Task<IActionResult> Device([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "put", "patch", "delete", "head", "options", Route = "v1/device")] HttpRequest request) =>
        new ContractResult(await endpoint.DeviceAsync(request, request.HttpContext.RequestAborted).ConfigureAwait(false));

    [Function("Health")]
    public IActionResult Health([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "put", "patch", "delete", "head", "options", Route = "health")] HttpRequest request) =>
        new ContractResult(DeviceEndpoint.Health(request));

    // The host may match this catch-all before a literal route (seen live: /health returned 404),
    // so the contract paths are served here too, exactly and case-sensitively, like Starlette.
    [Function("Fallback")]
    public async Task<IActionResult> Fallback([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "put", "patch", "delete", "head", "options", Route = "{*path}")] HttpRequest request) =>
        request.Path.Value switch
        {
            "/v1/device" => await Device(request).ConfigureAwait(false),
            "/health" => Health(request),
            _ => new ContractResult(DeviceEndpoint.NotFound),
        };
}
