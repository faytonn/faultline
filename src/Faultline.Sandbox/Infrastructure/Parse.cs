using System.Globalization;

namespace Faultline.Sandbox.Infrastructure;

/// <summary>Strict parsing of tool arguments. Money is a decimal string, dates are ISO 8601.</summary>
public static class Parse
{
    public static readonly IReadOnlySet<string> Currencies = new HashSet<string>(StringComparer.Ordinal) { "CZK", "EUR", "USD", "PLN" };

    public static bool TryMoney(string? text, int maxDecimals, out decimal value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 20)
        {
            return false;
        }

        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
        {
            return false;
        }

        return value.Scale <= maxDecimals && Math.Abs(value) < 10_000_000_000m;
    }

    public static bool TryDate(string? text, out DateOnly value) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    /// <summary>Formats money without the database's trailing zeros, keeping at least two decimals: 41.2000 becomes 41.20, 0.0350 becomes 0.035.</summary>
    public static string Money(decimal value)
    {
        var normalized = value / 1.000000000000000000000000000000000m;
        return normalized.Scale < 2
            ? normalized.ToString("F2", CultureInfo.InvariantCulture)
            : normalized.ToString(CultureInfo.InvariantCulture);
    }

    public static string Date(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
