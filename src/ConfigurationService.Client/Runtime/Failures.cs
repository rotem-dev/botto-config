using System.Globalization;
using System.Net;
using ConfigurationService.Client.Core;

namespace ConfigurationService.Client.Runtime;

/// <summary>ADR-0004 (d): how one attempt failed.</summary>
internal enum FailureClass { Transient, Definite, Rejected }

/// <summary>
/// A classified failure. Its message is built only from status codes and error names, never from response bodies, headers, tokens or values,
/// so it is safe to log and to show.
/// </summary>
internal sealed class ClientFailure(FailureClass failureClass, ConfigurationServiceErrorKind kind, string detail) : Exception(detail)
{
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    public FailureClass Class { get; } = failureClass;
    public ConfigurationServiceErrorKind Kind { get; } = kind;
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Set when the change stream was refused and the separate fresh token could then not be fetched: the stream waits longer.</summary>
    public bool AfterStreamRefusal { get; init; }

    /// <summary>Set when a 200 answer carried the unusable snapshot: access itself worked.</summary>
    public SnapshotRejectedException? Snapshot { get; init; }

    /// <summary>Generation of the client secret behind the token request or the token of the API call; null when none was involved.</summary>
    public int? Generation { get; set; }

    /// <summary>Marks the failure with the secret generation it belongs to.</summary>
    public ClientFailure Of(int? generation)
    {
        Generation = generation;
        return this;
    }

    public static ClientFailure Transport(Exception exception, string what)
    {
        var reason = exception switch
        {
            HttpRequestException http => $"{http.HttpRequestError}",
            _ => exception.GetType().Name,
        };
        return new ClientFailure(FailureClass.Transient, ConfigurationServiceErrorKind.Network, $"{what} failed: network error ({reason})");
    }

    public static ClientFailure TimedOut(string what) => new(FailureClass.Transient, ConfigurationServiceErrorKind.Timeout, $"{what} timed out");

    public static ClientFailure Denied() =>
        new(FailureClass.Definite, ConfigurationServiceErrorKind.AccessDenied, "the API refused access with a fresh token");

    public static ClientFailure NotAnEventStream() => new(FailureClass.Rejected, ConfigurationServiceErrorKind.InvalidSnapshot,
        "the change stream answer is not an event stream (wrong content type)");

    public static ClientFailure Unusable(SnapshotRejectedException rejected) =>
        new(FailureClass.Rejected, ConfigurationServiceErrorKind.InvalidSnapshot, rejected.Message) { Snapshot = rejected };

    /// <summary>An API status other than success, 401 and 403 (those are handled with a fresh token).</summary>
    public static ClientFailure FromApi(HttpResponseMessage response, TimeProvider time, string what) =>
        Transient(response, time, what)
        ?? new ClientFailure(FailureClass.Rejected, ConfigurationServiceErrorKind.InvalidSnapshot, $"{what} returned an unexpected status {Code(response)}");

    /// <summary>A token endpoint status other than success.</summary>
    public static ClientFailure FromTokenEndpoint(HttpResponseMessage response, TimeProvider time)
    {
        if (Transient(response, time, "the token request") is { } transient) return transient;
        return (int)response.StatusCode is >= 400 and < 500
            ? new ClientFailure(FailureClass.Definite, ConfigurationServiceErrorKind.TokenRefused, $"the token endpoint refused the client credentials (status {Code(response)})")
            : new ClientFailure(FailureClass.Transient, ConfigurationServiceErrorKind.ServerError, $"the token request returned an unexpected status {Code(response)}");
    }

    private static ClientFailure? Transient(HttpResponseMessage response, TimeProvider time, string what)
    {
        ConfigurationServiceErrorKind kind;
        if (response.StatusCode == HttpStatusCode.RequestTimeout) kind = ConfigurationServiceErrorKind.Timeout;
        else if (response.StatusCode == HttpStatusCode.TooManyRequests) kind = ConfigurationServiceErrorKind.TooManyRequests;
        else if ((int)response.StatusCode is >= 500 and <= 599) kind = ConfigurationServiceErrorKind.ServerError;
        else return null;
        return new ClientFailure(FailureClass.Transient, kind, $"{what} returned status {Code(response)}") { RetryAfter = ReadRetryAfter(response, time) };
    }

    private static TimeSpan? ReadRetryAfter(HttpResponseMessage response, TimeProvider time)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } at ? at - time.GetUtcNow() : null);
        if (wait is not { } w || w <= TimeSpan.Zero) return null;
        return w > MaxRetryAfter ? MaxRetryAfter : w;
    }

    private static string Code(HttpResponseMessage response) => ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
}
