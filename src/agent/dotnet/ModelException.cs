namespace TeamsSupport.Agent;

public sealed class ModelException(int statusCode, string? requestId, string? errorCode = null) : Exception
{
    public int StatusCode { get; } = statusCode;
    public string? RequestId { get; } = requestId;
    public string? ErrorCode { get; } = errorCode;
    public bool IsContentFiltered =>
        ErrorCode is not null &&
        (ErrorCode.StartsWith("content_policy_violation", StringComparison.Ordinal) ||
         ErrorCode.StartsWith("content_filter", StringComparison.Ordinal) ||
         ErrorCode.Contains("ResponsibleAIPolicyViolation", StringComparison.Ordinal));
}
