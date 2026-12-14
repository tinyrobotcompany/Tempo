using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;

namespace Tempo.Certificates.Worker;

/// <summary>The operator relay routes, on the worker app only (Q4). Authorization is
/// the approval token, checked by <see cref="OperatorEndpoint"/>, so the trigger is anonymous.</summary>
public sealed class OperatorFunctions(OperatorEndpoint endpoint, FactoryStep factory, CaAccountStep caAccount, RegistryRestoreStep restore)
{
    [Function("OperatorFactory")]
    public async Task<IActionResult> Factory([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "put", "patch", "delete", "head", "options", Route = "operator/v1/factory")] HttpRequest request) =>
        new OperatorResult(await endpoint.RunAsync(request, factory, request.HttpContext.RequestAborted).ConfigureAwait(false));

    [Function("OperatorCaAccount")]
    public async Task<IActionResult> CaAccount([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "put", "patch", "delete", "head", "options", Route = "operator/v1/ca-account")] HttpRequest request) =>
        new OperatorResult(await endpoint.RunAsync(request, caAccount, request.HttpContext.RequestAborted).ConfigureAwait(false));

    [Function("OperatorRegistryRestore")]
    public async Task<IActionResult> RegistryRestore([HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", "put", "patch", "delete", "head", "options", Route = "operator/v1/registry-restore")] HttpRequest request) =>
        new OperatorResult(await endpoint.RunAsync(request, restore, request.HttpContext.RequestAborted).ConfigureAwait(false));
}

/// <summary>Writes an operator reply: JSON, never cached.</summary>
public sealed class OperatorResult(OperatorResponse response) : IActionResult
{
    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext.Response;
        var body = System.Text.Encoding.UTF8.GetBytes(response.Text);
        http.StatusCode = response.Status;
        http.ContentType = "application/json";
        http.ContentLength = body.Length;
        http.Headers.CacheControl = "no-store";
        await http.Body.WriteAsync(body, context.HttpContext.RequestAborted).ConfigureAwait(false);
    }
}
