namespace Cshubben.Core.Features.Errors;

/// <summary>
/// Exceptions that are how the code says no, not crashes: a business rule, a validation or a missing item refused a request. They are
/// marked <see cref="ErrorKind.Expected"/>, get a hint, sort below real errors, raise no new-error toast and are not picked for a first look.
/// Matched on the type name without its namespace, so "FluentValidation.ValidationException" counts as "ValidationException".
/// </summary>
public static class ExpectedErrors
{
    public static readonly IReadOnlyList<string> Names = new[]
    {
        "DomainRuleException",
        "BusinessRuleException",
        "DomainException",
        "ValidationException",
        "NotFoundException",
        "EntityNotFoundException",
        "ConflictException",
    };

    public static bool IsExpected(string? exceptionType)
    {
        if (string.IsNullOrWhiteSpace(exceptionType)) return false;
        var name = ShortName(exceptionType);
        return Names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>What to do about it, for the page.</summary>
    public static string Hint(string exceptionType) =>
        "Expected rejection: " + ShortName(exceptionType) + " is how the code refuses a request (a business rule, a validation or a missing item), "
        + "not a crash. If it is noisy, log it as a warning or handle it where it is caught (a message consumer should reject it without retrying), "
        + "and find out who sends the requests that are refused.";

    /// <summary>The same in one sentence for Claude.</summary>
    public static string Sentence(string? exceptionType) =>
        "The exception type (" + ShortName(exceptionType ?? "") + ") marks an expected rejection: a business rule, validation or missing item refused the request. "
        + "Treat it as behaviour to explain (who sends these requests, should it be logged as an error, is it retried), not as a crash, unless the evidence says otherwise.";

    private static string ShortName(string type)
    {
        var dot = type.LastIndexOf('.');
        var plus = type.LastIndexOf('+');
        var cut = Math.Max(dot, plus);
        return cut >= 0 && cut < type.Length - 1 ? type[(cut + 1)..] : type;
    }
}
