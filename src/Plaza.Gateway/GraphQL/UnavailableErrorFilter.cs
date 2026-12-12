using HotChocolate.Execution;
using Plaza.ServiceDefaults;

namespace Plaza.Gateway.GraphQL;

/// <summary>
/// When a field fails because an internal service could not be reached (refused, timed out,
/// or its circuit is open; ADR 0022), the client gets a stable error code it can act on
/// instead of a generic execution error.
/// </summary>
public sealed class UnavailableErrorFilter : IErrorFilter
{
    public const string Code = "SERVICE_UNAVAILABLE";

    public IError OnError(IError error)
    {
        if (error.Exception is null || !HttpResilience.IsUnavailable(error.Exception, CancellationToken.None))
        {
            return error;
        }

        // A write that timed out may still have happened. Retrying with the same idempotency key
        // is safe: it returns that order if it was placed, and places it once if it was not.
        var message = error.Path?.ToString()?.Contains("placeOrder", StringComparison.Ordinal) == true
            ? "The order could not be confirmed in time. Send it again with the same idempotency key: you will get the same order, never a second one."
            : "A service needed for this field is unavailable. Try again shortly.";

        return ErrorBuilder.FromError(error)
            .SetMessage(message)
            .SetCode(Code)
            .SetException(null)
            .Build();
    }
}
