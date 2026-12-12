namespace Tempo.Certificates.Domain.Json;

/// <summary>Text CPython json.loads rejects with ValueError (decode, syntax or int-limit errors).</summary>
public sealed class InvalidJsonException : Exception
{
    public InvalidJsonException(string message)
        : base(message)
    {
    }
}
