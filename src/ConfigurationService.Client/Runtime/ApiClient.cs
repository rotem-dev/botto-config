using System.Net;
using System.Net.Http.Headers;
using ConfigurationService.Client.Core;

namespace ConfigurationService.Client.Runtime;

/// <summary>A snapshot read: either unchanged since the held revision, or a new validated snapshot.</summary>
internal readonly record struct FetchResult(Snapshot? Snapshot)
{
    public bool NotModified => Snapshot is null;
}

/// <summary>Authorized requests of one pair against the runtime routes.</summary>
internal sealed class ApiClient(HttpClient http, TokenClient tokens, PairSettings settings)
{
    private const string SnapshotRequest = "the snapshot request";
    private const string StreamRequest = "the change stream";

    /// <summary>One conditional snapshot read (ADR-0004 (g)).</summary>
    public async Task<FetchResult> FetchAsync(SnapshotRevision? held, bool retryWithFreshToken, CancellationToken ct)
    {
        HttpRequestMessage Request()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, settings.SnapshotUri);
            if (held is { } revision) request.Headers.TryAddWithoutValidation("If-None-Match", revision.ETag);
            return request;
        }

        var (answer, generation) = await SendAsync(Request, retryWithFreshToken, ct);
        using var response = answer;
        if (response.StatusCode == HttpStatusCode.NotModified && held is not null) return new FetchResult(null);
        if (response.StatusCode != HttpStatusCode.OK) throw ClientFailure.FromApi(response, settings.TimeProvider, SnapshotRequest).Of(generation);
        var body = await response.Content.ReadAsByteArrayAsync(ct);   // already buffered
        try { return new FetchResult(SnapshotParser.Parse(body)); }
        catch (SnapshotRejectedException rejected) { throw ClientFailure.Unusable(rejected).Of(generation); }
    }

    /// <summary>
    /// Opens the change stream. The response has headers only; the caller reads it and watches for silence. On 401 or 403 the request is sent
    /// once more with a separate fresh token. The shared token is not touched when the stream refuses that one too: only snapshot reads
    /// decide about the pair.
    /// </summary>
    public async Task<HttpResponseMessage> OpenStreamAsync(CancellationToken ct)
    {
        HttpRequestMessage Request()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, settings.ChangesUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            return request;
        }

        Task<HttpResponseMessage> Send(TokenClient.Token token) => SendOnceAsync(Request, token, HttpCompletionOption.ResponseHeadersRead, null, StreamRequest, ct);

        var shared = await tokens.GetAsync(null, ct);
        var response = await Send(shared);
        if (!Refused(response)) return Accept(response, shared.Generation);
        response.Dispose();
        try
        {
            var fresh = await tokens.RequestSeparateAsync(ct);
            response = await Send(fresh);
            if (Refused(response))
            {
                response.Dispose();
                throw ClientFailure.Denied().Of(fresh.Generation);
            }
            if (response.IsSuccessStatusCode) tokens.Adopt(fresh);
            return Accept(response, fresh.Generation);
        }
        catch (ClientFailure failure) when (failure.Class == FailureClass.Transient)
        {
            // The stream was refused once, and then the token endpoint or the retried stream request failed transiently: do not repeat
            // this every few seconds (each cycle costs a token request); the stream waits longer and reads keep polling.
            throw new ClientFailure(failure.Class, failure.Kind, failure.Message) { RetryAfter = failure.RetryAfter, AfterStreamRefusal = true }.Of(failure.Generation);
        }

        HttpResponseMessage Accept(HttpResponseMessage answer, int generation)
        {
            if (answer.StatusCode == HttpStatusCode.OK && answer.Content.Headers.ContentType?.MediaType == "text/event-stream") return answer;
            using (answer)
                throw (answer.StatusCode == HttpStatusCode.OK ? ClientFailure.NotAnEventStream() : ClientFailure.FromApi(answer, settings.TimeProvider, StreamRequest)).Of(generation);
        }
    }

    /// <summary>
    /// Sends a snapshot request with the cached token. On 401 or 403 a fresh token is requested and the request is sent once more; a second
    /// refusal is definite (ADR-0004 (d)). The revoked retry sends only once, with a token that was just requested.
    /// </summary>
    private async Task<(HttpResponseMessage Response, int Generation)> SendAsync(Func<HttpRequestMessage> create, bool retryWithFreshToken, CancellationToken ct)
    {
        string? refused = null;
        while (true)
        {
            var token = await tokens.GetAsync(refused, ct);
            var response = await SendOnceAsync(create, token, HttpCompletionOption.ResponseContentRead, settings.RequestTimeout, SnapshotRequest, ct);
            if (!Refused(response)) return (response, token.Generation);
            response.Dispose();
            if (!retryWithFreshToken || refused is not null)
            {
                tokens.Invalidate(token.Generation);
                throw ClientFailure.Denied().Of(token.Generation);
            }
            refused = token.Value;
        }
    }

    private static bool Refused(HttpResponseMessage response) => response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private async Task<HttpResponseMessage> SendOnceAsync(Func<HttpRequestMessage> create, TokenClient.Token token, HttpCompletionOption completion,
        TimeSpan? timeout, string what, CancellationToken ct)
    {
        using var timer = timeout is { } t ? new CancellationTokenSource(t, settings.TimeProvider) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer?.Token ?? CancellationToken.None);
        try
        {
            using var request = create();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
            return await http.SendAsync(request, completion, linked.Token);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException) { throw ClientFailure.TimedOut(what).Of(token.Generation); }
        catch (Exception e) { throw ClientFailure.Transport(e, what).Of(token.Generation); }
    }
}
