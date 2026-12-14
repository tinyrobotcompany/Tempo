using Microsoft.Azure.Functions.Worker;
using Tempo.Certificates.Application;

namespace Tempo.Certificates.Worker;

/// <summary>The daily registry export (design 9), with the backup identity; 03:17 UTC as #56's job.</summary>
public sealed class BackupFunctions(RegistryBackupJob job)
{
    [Function("RegistryBackup")]
    public Task RegistryBackup([TimerTrigger("0 17 3 * * *")] TimerInfo timer, CancellationToken cancellationToken) =>
        job.ExportAsync(cancellationToken);
}
