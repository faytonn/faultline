using System.Globalization;
using System.Text;

namespace Faultline.Sandbox.Infrastructure;

/// <summary>Opaque cursors. Today they encode an offset; agents must not rely on that.</summary>
public static class Paging
{
    public const int MaxLimit = 100;

    public static int Offset(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return 0;
        }

        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return text.StartsWith("o:", StringComparison.Ordinal) && int.TryParse(text[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                ? offset
                : throw ToolException.Validation("The cursor is not valid.");
        }
        catch (FormatException)
        {
            throw ToolException.Validation("The cursor is not valid.");
        }
    }

    public static int Limit(int? limit, int fallback = 50) =>
        limit is null ? fallback : limit is >= 1 and <= MaxLimit ? limit.Value : throw ToolException.Validation($"limit must be between 1 and {MaxLimit}.");

    public static string? Next(int offset, int returned, int limit, long total) =>
        offset + returned < total && returned == limit
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes("o:" + (offset + returned).ToString(CultureInfo.InvariantCulture)))
            : null;
}
