using System.Globalization;

namespace HRProTools.Web.Services;

public static class VacationDayText
{
    // Remove padding such as 12.00 without rounding imported balances or changing the ledger.
    public static string Format(decimal days, IFormatProvider? provider = null) =>
        days.ToString("0.############################", provider ?? CultureInfo.CurrentCulture);
}
