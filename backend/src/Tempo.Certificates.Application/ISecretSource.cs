namespace Tempo.Certificates.Application;

/// <summary>Reads a secret's current value (Key Vault).</summary>
public interface ISecretSource
{
    Task<string> GetSecretAsync(string name, CancellationToken cancellationToken);
}
