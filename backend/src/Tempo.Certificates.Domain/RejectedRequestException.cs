namespace Tempo.Certificates.Domain;

/// <summary>
/// A request the wire contract refuses. <see cref="Code"/> is the exact
/// <c>{"error": code}</c> value and <see cref="Status"/> the HTTP status
/// (protocol.py <c>Rejected</c>).
/// </summary>
public sealed class RejectedRequestException : Exception
{
    public RejectedRequestException(string code, int status = 400)
        : base(code)
    {
        Code = code;
        Status = status;
    }

    public string Code { get; }

    public int Status { get; }
}
