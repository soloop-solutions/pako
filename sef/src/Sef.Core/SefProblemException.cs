namespace Sef.Core;

public sealed class SefProblemException(string code, int status, string? message = null) : Exception(message ?? code)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}
