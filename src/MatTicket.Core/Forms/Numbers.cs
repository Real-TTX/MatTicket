using System.Globalization;
using System.Text.RegularExpressions;

namespace MatTicket.Core.Forms;

/// <summary>Numbers as people type them: "1.500", "1.500,50", "1500,5", "1500.5" and "1,500.50".</summary>
public static partial class Numbers
{
    [GeneratedRegex(@"^[+-]?\d{1,3}(\.\d{3})+(,\d+)?$")]
    private static partial Regex GermanGroups();

    [GeneratedRegex(@"^[+-]?\d{1,3}(,\d{3})+\.\d+$")]
    private static partial Regex EnglishGroups();

    [GeneratedRegex(@"^[+-]?\d+([.,]\d+)?$")]
    private static partial Regex Plain();

    public static bool TryParse(string? text, out decimal number)
    {
        var t = (text ?? "").Trim().Replace(" ", "", StringComparison.Ordinal);
        var plain = GermanGroups().IsMatch(t) ? t.Replace(".", "", StringComparison.Ordinal).Replace(',', '.')
            : EnglishGroups().IsMatch(t) ? t.Replace(",", "", StringComparison.Ordinal)
            : Plain().IsMatch(t) ? t.Replace(',', '.')
            : "";
        return decimal.TryParse(plain, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number);
    }
}
