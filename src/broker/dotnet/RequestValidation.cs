namespace TeamsSupport.Web;

/// <summary>Validates and bounds values taken from request routes, headers and bodies.</summary>
public static class RequestValidation
{
    /// <summary>Largest frame or overview the broker accepts, in bytes.</summary>
    public const int MaxFrameBytes = 4 * 1024 * 1024;

    /// <summary>Returns the trimmed text when it has 1 to <paramref name="maximum"/> characters.</summary>
    public static string Text(string? value, string name, int maximum)
    {
        value = value?.Trim();
        return !string.IsNullOrEmpty(value) && value.Length <= maximum
            ? value
            : throw ApiException.Invalid($"{name} must contain 1-{maximum} characters.");
    }

    /// <summary>Returns the value when it is a UUID.</summary>
    public static string Uuid(string? value) =>
        Guid.TryParse(value, out _)
            ? value!
            : throw ApiException.Invalid("A valid UUID is required.");

    /// <summary>Returns the value when it is null or a plausible Foundry response ID.</summary>
    public static string? ResponseId(string? value) =>
        value is null ||
        (value.Length is > 0 and <= 256 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            ? value
            : throw ApiException.Invalid("specialistResponseId is not a valid response id.");

    /// <summary>Shortens text for a single log line.</summary>
    public static string Clip(string? value, int maximum) =>
        string.IsNullOrEmpty(value) ? "" :
        (value.Length > maximum ? value[..maximum] : value).ReplaceLineEndings(" ");
}
