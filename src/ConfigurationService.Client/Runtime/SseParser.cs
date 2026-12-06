using System.Text;

namespace ConfigurationService.Client.Runtime;

/// <summary>One dispatched server-sent event.</summary>
internal sealed record SseMessage(string Event, string Data, string? Id);

/// <summary>
/// Incremental server-sent events parser: bytes may be split anywhere, lines end with LF or CRLF, several data lines are joined with LF,
/// lines starting with ':' are comments, "retry" is ignored and an event is dispatched on an empty line (ADR-0004 (g)).
/// </summary>
internal sealed class SseParser
{
    private const int MaxLength = 64 * 1024;   // revision events are tiny; anything this long is not our stream

    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _data = new();
    private bool _hasData;
    private bool _first = true;
    private string? _event;
    private string? _id;

    public IReadOnlyList<SseMessage> Feed(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[_decoder.GetCharCount(bytes, flush: false)];
        var count = _decoder.GetChars(bytes, chars, flush: false);
        List<SseMessage>? messages = null;
        for (var i = 0; i < count; i++)
        {
            if (chars[i] != '\n')
            {
                if (_line.Length >= MaxLength) throw new InvalidDataException("A line of the change stream is too long.");
                _line.Append(chars[i]);
                continue;
            }
            if (_line.Length > 0 && _line[^1] == '\r') _line.Length--;
            var line = _line.ToString();
            _line.Clear();
            if (_first) { line = line.TrimStart((char)0xFEFF); _first = false; }   // byte order mark
            if (Line(line) is { } message) (messages ??= []).Add(message);
        }
        return messages ?? [];
    }

    private SseMessage? Line(string line)
    {
        if (line.Length == 0) return Dispatch();
        if (line[0] == ':') return null;   // comment: heartbeat
        var colon = line.IndexOf(':');
        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? "" : line[(colon + 1)..];
        if (value.StartsWith(' ')) value = value[1..];
        switch (field)
        {
            case "event":
                _event = value;
                break;
            case "data":
                if (_data.Length + value.Length > MaxLength) throw new InvalidDataException("An event of the change stream is too long.");
                if (_hasData) _data.Append('\n');
                _data.Append(value);
                _hasData = true;
                break;
            case "id":
                _id = value;
                break;
        }
        return null;
    }

    private SseMessage? Dispatch()
    {
        // A revision event without data is dispatched too: the client treats it as malformed and reads the snapshot.
        var message = _event is null && !_hasData ? null : new SseMessage(_event ?? "message", _data.ToString(), _id);
        _event = null;
        _id = null;
        _hasData = false;
        _data.Clear();
        return message;
    }
}
