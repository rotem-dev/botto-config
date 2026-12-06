using System.Globalization;
using ConfigurationService.Client.Core;
using Microsoft.Extensions.Configuration;
using static ConfigurationService.Client.Tests.Snapshots;

namespace ConfigurationService.Client.Tests;

/// <summary>ADR-0004 (a): setting names as .NET paths.</summary>
public sealed class PathMappingTests
{
    [Theory]
    [InlineData("Http.TimeoutSeconds", "Http:TimeoutSeconds")]
    [InlineData("a:b.c", "a:b:c")]
    [InlineData("Mail-From_x", "Mail-From_x")]
    public void Dots_become_colons(string name, string path) => Assert.Equal(path, PathMapping.ToPath(name));

    [Theory]
    [InlineData("Http.Timeout", "http:timeout")]
    [InlineData("Mail", "Mail.From")]
    [InlineData("MAIL", "mail:from.address")]
    [InlineData("Mail.From", "mail.from")]
    [InlineData("a:b.c", "A.B")]
    [InlineData("Mail", "Mail.")]
    public void Colliding_names_are_found_in_either_order(string a, string b)
    {
        var expected = new[] { a, b }.Order(StringComparer.Ordinal);
        Assert.Equal(expected, PathMapping.FindCollisions([a, "Other", b]));
        Assert.Equal(expected, PathMapping.FindCollisions([b, a]));
    }

    [Theory]
    [InlineData("Mail", "Mailer")]
    [InlineData("Mail.From", "Mail.FromName")]
    [InlineData("Mail.From", "Mail.To")]
    [InlineData("Mail-From", "Mail.From")]
    [InlineData("Mail_From", "Mail.From")]
    [InlineData("From", "Mail.From")]
    public void Distinct_names_do_not_collide(string a, string b) => Assert.Empty(PathMapping.FindCollisions([a, b]));
}

/// <summary>ADR-0004 (c): every row of the value formatting table, bound to typed options.</summary>
public sealed class FormattingTests
{
    private static IConfigurationRoot Bind(params string[] entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(Parse(entries).Values.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();

    [Theory]
    [InlineData("\"plain\"", "plain")]
    [InlineData("\"  not trimmed \"", "  not trimmed ")]
    [InlineData("\"\"", "")]
    [InlineData("\"1.50\"", "1.50")]
    public void Text_is_unchanged_and_an_empty_string_is_present(string json, string expected) =>
        Assert.Equal(expected, Parse(Entry("T", "text", json)).Values["T"]);

    [Theory]
    [InlineData("30", "30")]
    [InlineData("30.0", "30")]
    [InlineData("-0", "0")]
    [InlineData("-0.000", "0")]
    [InlineData("1.50", "1.5")]
    [InlineData("1e3", "1000")]
    [InlineData("1.5E-3", "0.0015")]
    [InlineData("-12.340", "-12.34")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("0.0000000000000000000000000001", "0.0000000000000000000000000001")]
    public void Numbers_and_numeric_list_items_are_fixed_point_without_trailing_zeros(string json, string expected)
    {
        Assert.Equal(expected, Parse(Entry("N", "number", json)).Values["N"]);
        Assert.Equal(expected, Parse(Entry("L", "list", $"[{json}]")).Values["L:0"]);
        Assert.Equal(expected, Parse(Entry("J", "json", $"{{\"n\":{json}}}")).Values["J:n"]);
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("1e-400")]
    [InlineData("0.12345678901234567890123456789012345")]
    [InlineData("123456789012345678901234567890123")]
    public void Json_numbers_that_decimal_cannot_hold_exactly_keep_their_raw_text(string raw)
    {
        Assert.Equal(raw, Parse(Entry("J", "json", $"[{raw}]")).Values["J:0"]);
        Assert.Equal(raw, Parse(Entry("J", "json", raw)).Values["J"]);
    }

    [Fact]
    public void A_number_key_outside_decimal_makes_the_snapshot_unusable()
    {
        var e = Assert.Throws<SnapshotRejectedException>(() => Parse(Entry("N", "number", "1e400")));
        Assert.Equal(["N"], e.Keys);
        Assert.Throws<SnapshotRejectedException>(() => Parse(Entry("L", "list", "[1e400]")));
    }

    [Fact]
    public void Booleans_are_lowercase_everywhere()
    {
        var v = Parse(Entry("B", "boolean", "true"), Entry("L", "list", "[false,true]"), Entry("J", "json", """{"on":false}""")).Values;
        Assert.Equal(("true", "false", "true", "false"), (v["B"], v["L:0"], v["L:1"], v["J:on"]));
    }

    private sealed class Typed
    {
        public HttpPart Http { get; set; } = new();
        public string[] Domains { get; set; } = [];
        public List<decimal> Rates { get; set; } = [];
        public List<bool> Flags { get; set; } = [];
        public QuotaPart Quota { get; set; } = new();
        public int Scalar { get; set; }
        public string Name { get; set; } = "default-name";
        public double Big { get; set; }
    }

    private sealed class HttpPart
    {
        public int TimeoutSeconds { get; set; } = 7;
        public long Large { get; set; }
        public bool Enabled { get; set; }
    }

    private sealed class QuotaPart
    {
        public Dictionary<string, int> Hosts { get; set; } = [];
        public List<Server> Servers { get; set; } = [];
        public string Label { get; set; } = "unlabelled";
        public int[] Empty { get; set; } = [9];
    }

    private sealed class Server
    {
        public string Host { get; set; } = "";
        public int Port { get; set; } = 25;
    }

    [Fact]
    public void Every_value_type_binds_to_typed_options()
    {
        var config = Bind(
            Entry("Http.TimeoutSeconds", "number", "30.0"), Entry("Http:Large", "number", "1e12"), Entry("Http.Enabled", "boolean", "true"),
            Entry("Domains", "list", """["a.example","b.example"]"""), Entry("Rates", "list", "[1.50,2]"), Entry("Flags", "list", "[true,false]"),
            Entry("Quota", "json", """{"Hosts":{"example.com":5},"Servers":[{"Host":"h1","Port":587},{"Host":"h2","Port":null}],"Label":null,"Empty":[]}"""),
            Entry("Scalar", "json", "42"), Entry("Name", "json", "\"from-json\""), Entry("Big", "json", "1e300"));
        var o = config.Get<Typed>()!;
        Assert.Equal((30, 1_000_000_000_000L, true), (o.Http.TimeoutSeconds, o.Http.Large, o.Http.Enabled));
        Assert.Equal(["a.example", "b.example"], o.Domains);
        Assert.Equal([1.5m, 2m], o.Rates);
        Assert.Equal([true, false], o.Flags);
        Assert.Equal(5, o.Quota.Hosts["example.com"]);
        Assert.Equal([("h1", 587), ("h2", 25)], o.Quota.Servers.Select(s => (s.Host, s.Port)));
        Assert.Equal("unlabelled", o.Quota.Label);
        Assert.Equal([9], o.Quota.Empty);
        Assert.Equal((42, "from-json", 1e300), (o.Scalar, o.Name, o.Big));
    }

    [Theory]
    [InlineData("list", "[]")]
    [InlineData("json", "{}")]
    [InlineData("json", "[]")]
    [InlineData("json", "null")]
    [InlineData("json", """{"a":{},"b":[],"c":null,"d":[{}]}""")]
    [InlineData("text", "null")]
    [InlineData("number", "null")]
    [InlineData("boolean", "null")]
    [InlineData("list", "null")]
    public void Empty_collections_and_null_are_missing(string type, string json)
    {
        Assert.Empty(Parse(Entry("K", type, json)).Values);
        Assert.False(Bind(Entry("K", type, json)).GetSection("K").Exists());
    }

    [Fact]
    public void Nested_json_flattens_to_sub_paths_and_dots_inside_property_names_stay()
    {
        var v = Parse(Entry("Mail.Quota", "json", """{"example.com":5,"a":[[1,2],{"b":"x"}]}""")).Values;
        Assert.Equal(["Mail:Quota:a:0:0", "Mail:Quota:a:0:1", "Mail:Quota:a:1:b", "Mail:Quota:example.com"], v.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Formatting_ignores_the_host_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            var odd = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            odd.NumberFormat.NumberDecimalSeparator = ",";
            odd.NumberFormat.NegativeSign = "~";
            CultureInfo.CurrentCulture = odd;
            var v = Parse(Entry("N", "number", "-1234.5"), Entry("L", "list", "[2.5]"), Entry("J", "json", "[-0.25]")).Values;
            Assert.Equal(("-1234.5", "2.5", "-0.25"), (v["N"], v["L:0"], v["J:0"]));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}

/// <summary>ADR-0004 (b) and (g): what makes a snapshot unusable, revision order and effective change.</summary>
public sealed class SnapshotValidationTests
{
    [Fact]
    public void The_openapi_example_snapshot_parses()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "ConfigurationService.slnx"))) dir = dir.Parent;
        var s = ParseBody(File.ReadAllText(Path.Combine(dir.FullName, "openapi", "examples", "consumer-snapshot.json")));
        Assert.Equal(new SnapshotRevision(Epoch, 42), s.Revision);
        Assert.Equal("true", s.Values["Feature:Checkout:Enabled"]);
        Assert.Equal("30", s.Values["Http:TimeoutSeconds"]);
        Assert.Equal("example.org", s.Values["Mail:AllowedDomains:1"]);
    }

    [Fact]
    public void Unknown_extra_properties_are_ignored()
    {
        var s = ParseBody($$"""{"revision":{"epoch":"{{Epoch}}","number":3,"x":1},"extra":[],"values":[{"key":"K","type":"text","value":"v","source":"global"}]}""");
        Assert.Equal("v", s.Values["K"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"revision":{"epoch":"not-a-guid","number":1},"values":[]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1.5},"values":[]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":"1"},"values":[]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1}}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1},"values":{}}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1},"values":[1]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1},"values":[{"type":"text","value":"v"}]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1},"values":[{"key":"","type":"text","value":"v"}]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1},"values":[{"key":"K","type":"date","value":"v"}]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1},"values":[{"key":"K","type":"text"}]}""")]
    [InlineData("""{"revision":{"epoch":"5f0c2f0e-6a52-4a3c-9f55-0d2c1b0a7e11","number":1},"values":[{"key":"K","type":"text","value":"\ud800"}]}""")]
    public void Malformed_snapshots_are_rejected(string body)
    {
        var e = Assert.Throws<SnapshotRejectedException>(() => ParseBody(body));
        Assert.False(e.BreaksPathRules);
    }

    [Theory]
    [InlineData("text", "1")]
    [InlineData("text", "{}")]
    [InlineData("number", "\"1\"")]
    [InlineData("boolean", "\"true\"")]
    [InlineData("list", "\"a\"")]
    [InlineData("list", "[null]")]
    [InlineData("list", "[{}]")]
    [InlineData("list", "[[1]]")]
    [InlineData("list", "[1,\"a\"]")]
    [InlineData("list", "[true,1]")]
    public void Values_that_do_not_match_their_type_are_rejected_naming_the_key_only(string type, string json)
    {
        var e = Assert.Throws<SnapshotRejectedException>(() => Parse(Text("Fine", "ok"), Entry("Broken.Key", type, json)));
        Assert.Equal(["Broken.Key"], e.Keys);
    }

    [Theory]
    [InlineData("Http.Timeout", "http:timeout")]
    [InlineData("Mail", "Mail.From")]
    [InlineData("Same", "same")]
    public void Colliding_keys_reject_the_whole_snapshot_even_when_a_value_is_null(string a, string b)
    {
        var e = Assert.Throws<SnapshotRejectedException>(() => Parse(Entry(a, "text", "null"), Text(b, "sentinel-value"), Text("Fine", "ok")));
        Assert.True(e.BreaksPathRules);
        Assert.Equal(new[] { a, b }.Order(StringComparer.Ordinal), e.Keys);
        Assert.Contains(a, e.Message);
        Assert.DoesNotContain("sentinel-value", e.ToString());
    }

    [Theory]
    [InlineData("""{"":1}""")]
    [InlineData("""{"secretprop:x":1}""")]
    [InlineData("""{"secretprop":1,"SecretProp":2}""")]
    [InlineData("""{"secretprop":1,"secretprop":2}""")]
    [InlineData("""[1,[{"ok":{"secretprop:":1}}]]""")]
    public void Unusable_property_names_reject_the_whole_snapshot_without_quoting_them(string json)
    {
        var e = Assert.Throws<SnapshotRejectedException>(() => Parse(Text("Fine", "ok"), Entry("Doc", "json", json)));
        Assert.True(e.BreaksPathRules);
        Assert.Equal(["Doc"], e.Keys);
        Assert.DoesNotContain("secretprop", e.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"example.com":5,"example_com":6}""")]
    [InlineData("""{"a":{"id":1},"b":{"ID":2}}""")]
    [InlineData("""[{"id":1},{"Id":2}]""")]
    [InlineData("""{" ":"a:b","list":[":",""]}""")]
    public void Other_property_names_are_accepted(string json) => Assert.NotEmpty(Parse(Entry("Doc", "json", json)).Values);

    [Fact]
    public void Revision_order_within_and_across_epochs()
    {
        var held = new SnapshotRevision(Epoch, 10);
        Assert.Equal(RevisionOrder.NewEpoch, SnapshotRevision.Compare(null, held));
        Assert.Equal(RevisionOrder.Newer, SnapshotRevision.Compare(held, new(Epoch, 11)));
        Assert.Equal(RevisionOrder.Same, SnapshotRevision.Compare(held, new(Epoch, 10)));
        Assert.Equal(RevisionOrder.Older, SnapshotRevision.Compare(held, new(Epoch, 9)));
        Assert.Equal(RevisionOrder.NewEpoch, SnapshotRevision.Compare(held, new(OtherEpoch, 1)));
        Assert.Equal($"W/\"{Epoch}.10\"", held.ETag);
    }

    [Fact]
    public void Effective_change_is_ordinal_over_paths_and_values()
    {
        var a = Parse(Text("A", "1"), Text("B", "x")).Values;
        Assert.Equal(0, Snapshot.CountChanges(a, Parse(Text("B", "x"), Text("A", "1")).Values));
        Assert.Equal(0, Snapshot.CountChanges(a, Parse(Entry("A", "number", "1.0"), Text("B", "x"), Entry("C", "list", "[]")).Values));   // same strings
        Assert.Equal(1, Snapshot.CountChanges(a, Parse(Text("A", "1"), Text("B", "X")).Values));
        Assert.Equal(1, Snapshot.CountChanges(a, Parse(Text("A", "1")).Values));                                          // removed
        Assert.Equal(1, Snapshot.CountChanges(a, Parse(Text("A", "1"), Text("B", "x"), Text("C", "")).Values));           // added
        Assert.Equal(2, Snapshot.CountChanges(a, Parse(Text("a", "1"), Text("B", "x")).Values));                          // case of a path
    }

    [Fact]
    public void Key_names_in_messages_are_made_safe_and_bounded()
    {
        var text = SnapshotRejectedException.Describe([.. Enumerable.Range(0, 25).Select(i => $"K{i}\n")]);
        Assert.DoesNotContain('\n', text);
        Assert.Contains("and 5 more", text);
    }
}
