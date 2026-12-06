using System.Text;
using System.Text.Json;
using ConfigurationService.Client.Core;

namespace ConfigurationService.Client.Tests;

/// <summary>Builds runtime snapshot bodies as the API writes them.</summary>
internal static class Snapshots
{
    public static readonly Guid Epoch = Guid.Parse("5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11");
    public static readonly Guid OtherEpoch = Guid.Parse("0b7a0f52-7a1d-4f43-9f1e-6f6b4a0e2c99");

    public static string Entry(string key, string type, string valueJson) =>
        $$"""{"key":{{JsonSerializer.Serialize(key)}},"type":"{{type}}","value":{{valueJson}}}""";

    public static string Text(string key, string value) => Entry(key, "text", JsonSerializer.Serialize(value));

    public static string Body(long number, params string[] entries) => BodyIn(Epoch, number, entries);

    public static string BodyIn(Guid epoch, long number, params string[] entries) =>
        $$"""{"revision":{"epoch":"{{epoch}}","number":{{number}}},"values":[{{string.Join(",", entries)}}]}""";

    public static Snapshot Parse(params string[] entries) => ParseBody(Body(1, entries));

    public static Snapshot ParseBody(string body) => SnapshotParser.Parse(Encoding.UTF8.GetBytes(body));
}
