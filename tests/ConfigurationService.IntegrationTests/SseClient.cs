using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace ConfigurationService.IntegrationTests;

public sealed record SseEvent(string Event, string? Id, JsonNode? Data);

/// <summary>Minimal SSE reader over an in-memory test server stream.</summary>
public sealed class SseClient : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<SseEvent?> _events = Channel.CreateUnbounded<SseEvent?>();
    private readonly Task _pump;
    public int Heartbeats;
    public HttpStatusCode Status => _response.StatusCode;
    public string? ContentType => _response.Content.Headers.ContentType?.MediaType;

    private SseClient(HttpResponseMessage response, Stream stream)
    {
        _response = response;
        _pump = Task.Run(async () =>
        {
            try
            {
                using var reader = new StreamReader(stream);
                string? ev = null, id = null; var data = new List<string>();
                while (!_cts.IsCancellationRequested && await reader.ReadLineAsync(_cts.Token) is { } line)
                {
                    if (line.StartsWith(':')) { Interlocked.Increment(ref Heartbeats); continue; }
                    if (line.Length == 0)
                    {
                        if (ev is not null) _events.Writer.TryWrite(new SseEvent(ev, id, data.Count > 0 ? JsonNode.Parse(string.Join("\n", data)) : null));
                        ev = null; id = null; data.Clear(); continue;
                    }
                    if (line.StartsWith("event:")) ev = line[6..].Trim();
                    else if (line.StartsWith("id:")) id = line[3..].Trim();
                    else if (line.StartsWith("data:")) data.Add(line[5..].Trim());
                }
            }
            catch (Exception) { /* stream closed or cancelled */ }
            finally { _events.Writer.TryWrite(null); _events.Writer.TryComplete(); }
        });
    }

    public static async Task<SseClient> ConnectAsync(HttpClient client, string path = "/v1/runtime/changes")
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        return new SseClient(res, res.IsSuccessStatusCode ? await res.Content.ReadAsStreamAsync() : new MemoryStream());
    }

    /// <summary>The next event, or null when the stream ended or the timeout elapsed.</summary>
    public async Task<SseEvent?> NextAsync(TimeSpan timeout)
    {
        using var t = new CancellationTokenSource(timeout);
        try { return await _events.Reader.ReadAsync(t.Token); }
        catch (OperationCanceledException) { return null; }
        catch (ChannelClosedException) { return null; }
    }

    /// <summary>True when the server closed the stream within the timeout.</summary>
    public async Task<bool> EndsWithinAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var left = deadline - DateTime.UtcNow;
            using var t = new CancellationTokenSource(left);
            try { if (await _events.Reader.ReadAsync(t.Token) is null) return true; }
            catch (ChannelClosedException) { return true; }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _response.Dispose();
        try { await _pump.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        _cts.Dispose();
    }
}
