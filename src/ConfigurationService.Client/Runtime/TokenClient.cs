using System.Text.Json;

namespace ConfigurationService.Client.Runtime;

/// <summary>Client-credentials tokens of one pair: cached, renewed before expiry, one request at a time (ADR-0004 (g)).</summary>
internal sealed class TokenClient(HttpClient http, PairSettings settings, string pairName) : IDisposable
{
    private static readonly TimeSpan MinimumMargin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AssumedLifetime = TimeSpan.FromSeconds(60);

    /// <param name="Value">The access token.</param>
    /// <param name="IssuedAt">When it was requested.</param>
    /// <param name="UsableFor">How long it may be reused.</param>
    /// <param name="Generation">Generation of the client secret that was sent for it.</param>
    internal sealed record Token(string Value, long IssuedAt, TimeSpan UsableFor, int Generation);

    // A class, not a record: nothing may ever print the secret.
    private sealed class Credential(string secret, int generation)
    {
        public string Secret { get; } = secret;
        public int Generation { get; } = generation;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _swap = new();   // the secret and the cached token change together; never held while waiting
    private volatile Credential _credential = new(settings.ClientSecret, 1);
    private volatile Token? _cached;

    /// <summary>Generation of the secret in use: 1 for the registration value, then one more for every change.</summary>
    public int Generation => _credential.Generation;

    /// <summary>Takes a new client secret and drops the cached token. False when the value is the one already in use.</summary>
    public bool TryChangeSecret(string secret, out int generation)
    {
        lock (_swap)
        {
            var current = _credential;
            generation = current.Generation;
            if (string.Equals(current.Secret, secret, StringComparison.Ordinal)) return false;
            _credential = new Credential(secret, ++generation);
            _cached = null;
            return true;
        }
    }

    /// <summary>
    /// Forgets the cached token when it belongs to this secret generation, so the next call asks for a new one. A token of another
    /// generation stays: what led here says nothing about it.
    /// </summary>
    public void Invalidate(int generation)
    {
        lock (_swap)
            if (_cached?.Generation == generation) _cached = null;
    }

    /// <param name="refused">A token the API just refused: it is never returned again.</param>
    /// <param name="ct">Cancels the wait and the request.</param>
    public async Task<Token> GetAsync(string? refused, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } cached && cached.Value != refused && settings.TimeProvider.GetElapsedTime(cached.IssuedAt) < cached.UsableFor)
                return cached;
            _cached = null;
            var token = await RequestCountedAsync(ct);
            Keep(token);
            return token;
        }
        finally { _gate.Release(); }
    }

    /// <summary>A new token that leaves the cache as it is, for a refusal that so far concerns only one caller.</summary>
    public async Task<Token> RequestSeparateAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await RequestCountedAsync(ct); }
        finally { _gate.Release(); }
    }

    /// <summary>Caches a separately requested token, once the API has accepted it.</summary>
    public void Adopt(Token token) => Keep(token);

    public void Dispose() => _gate.Dispose();

    // A token of a secret that was replaced while it was requested serves the caller that asked for it, but is not kept.
    private void Keep(Token token)
    {
        lock (_swap)
            if (token.Generation == _credential.Generation) _cached = token;
    }

    private async Task<Token> RequestCountedAsync(CancellationToken ct)
    {
        var credential = _credential;
        try
        {
            var token = await RequestAsync(credential, ct);
            ClientMetrics.TokenRequest(pairName, "ok");
            return token;
        }
        catch (ClientFailure failure)
        {
            ClientMetrics.TokenRequest(pairName, failure.Class == FailureClass.Definite ? "refused" : "transient");
            failure.Generation = credential.Generation;
            throw;
        }
    }

    private async Task<Token> RequestAsync(Credential credential, CancellationToken ct)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "client_credentials"), new("client_id", settings.ClientId), new("client_secret", credential.Secret),
        };
        if (settings.Scope is { } scope) form.Add(new("scope", scope));

        var issuedAt = settings.TimeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(settings.RequestTimeout, settings.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        byte[] body;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
            using var response = await http.SendAsync(request, linked.Token);
            if (!response.IsSuccessStatusCode) throw ClientFailure.FromTokenEndpoint(response, settings.TimeProvider);
            body = await response.Content.ReadAsByteArrayAsync(linked.Token);
        }
        catch (ClientFailure) { throw; }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException) { throw ClientFailure.TimedOut("the token request"); }
        catch (Exception e) { throw ClientFailure.Transport(e, "the token request"); }
        return Read(body, issuedAt, credential.Generation);
    }

    private static Token Read(byte[] body, long issuedAt, int generation)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String
                && t.GetString() is { Length: > 0 } value && value.All(c => c is > ' ' and <= '~'))   // anything else cannot go into a header
            {
                var lifetime = root.TryGetProperty("expires_in", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var seconds) && seconds > 0
                    ? TimeSpan.FromSeconds(seconds)
                    : AssumedLifetime;
                // Renew max(30 s, 20 %) before expiry, but never earlier than half way: a very short token is still reused.
                var margin = TimeSpan.FromTicks(Math.Min(Math.Max(MinimumMargin.Ticks, lifetime.Ticks / 5), lifetime.Ticks / 2));
                return new Token(value, issuedAt, lifetime - margin, generation);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }   // never surface the parser message: it can quote the body
        throw new ClientFailure(FailureClass.Transient, ConfigurationServiceErrorKind.ServerError, "the token response could not be used");
    }
}
