using System.Globalization;
using System.Numerics;

namespace ConfigurationService.Client.Core;

/// <summary>ADR-0004 (c): numbers become invariant fixed-point strings without exponent or trailing zeros.</summary>
internal static class NumberFormatting
{
    private const string FixedPoint = "0.############################";   // 28 places, the largest decimal scale

    public static string Format(decimal value) => value == 0m ? "0" : value.ToString(FixedPoint, CultureInfo.InvariantCulture);

    /// <summary>A number of a number key or numeric list item: parsed as decimal, as the API validates it. False when out of range.</summary>
    public static bool TryFormatDecimal(string raw, out string formatted)
    {
        formatted = "";
        if (!TryParse(raw, out var d)) return false;
        formatted = Format(d);
        return true;
    }

    /// <summary>A number inside a json value: formatted as decimal when decimal holds it exactly, otherwise the raw JSON text.</summary>
    public static string FormatJsonNumber(string raw)
    {
        if (!TryParse(raw, out var d)) return raw;
        var formatted = Format(d);
        return Canonical(raw) == Canonical(formatted) ? formatted : raw;
    }

    private static bool TryParse(string raw, out decimal value) => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>Sign, significant digits and power of ten: equal for two number texts exactly when they denote the same number.</summary>
    private static (bool Negative, string Digits, BigInteger Exponent) Canonical(string text)
    {
        var negative = text.StartsWith('-');
        var body = text.TrimStart('-', '+');
        var exponent = BigInteger.Zero;
        var e = body.IndexOfAny(['e', 'E']);
        if (e >= 0)
        {
            exponent = BigInteger.Parse(body[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            body = body[..e];
        }
        var point = body.IndexOf('.');
        if (point >= 0)
        {
            exponent -= body.Length - point - 1;
            body = body.Remove(point, 1);
        }
        var trimmed = body.TrimEnd('0');
        exponent += body.Length - trimmed.Length;
        trimmed = trimmed.TrimStart('0');
        return trimmed.Length == 0 ? (false, "0", BigInteger.Zero) : (negative, trimmed, exponent);
    }
}
