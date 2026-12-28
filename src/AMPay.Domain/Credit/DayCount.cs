using AMPay.Domain.Enums;

namespace AMPay.Domain.Credit;

/// <summary>
/// Interest by the day. A 29-day loan may not carry a full month's interest (Loan Company v
/// NCR, 2025): every day carries the monthly rate over the days in its own month, so a full
/// calendar month never comes to more than the monthly rate. Long-term kinds use the yearly
/// rate over 365. Days run from the start date up to, but not including, the end date.
/// </summary>
public static class DayCount
{
    /// <summary>Interest on <paramref name="balance"/> for the days [from, to), unrounded.</summary>
    public static decimal Interest(decimal balance, decimal monthlyRate, InterestMethod method, DateTime from, DateTime to)
    {
        var start = from.Date;
        var end = to.Date;
        if (end <= start || balance <= 0m || monthlyRate <= 0m) return 0m;
        if (method == InterestMethod.AnnualBy365)
            return balance * monthlyRate * 12m / 365m * (end - start).Days;

        var total = 0m;
        var d = start;
        while (d < end)
        {
            var nextMonth = new DateTime(d.Year, d.Month, 1).AddMonths(1);
            var segmentEnd = nextMonth < end ? nextMonth : end;
            total += balance * monthlyRate * (segmentEnd - d).Days / DateTime.DaysInMonth(d.Year, d.Month);
            d = segmentEnd;
        }
        return total;
    }

    /// <summary>One day's interest, unrounded.</summary>
    public static decimal OneDay(decimal balance, decimal monthlyRate, InterestMethod method, DateTime day) =>
        Interest(balance, monthlyRate, method, day, day.Date.AddDays(1));

    /// <summary>
    /// The k-th due date (k = 0 is the first). A first due date on the last day of a month keeps
    /// every later one on the last day too: 30 April, 31 May, 30 June.
    /// </summary>
    public static DateTime DueDate(DateTime first, int k)
    {
        var f = first.Date;
        if (f.Day != DateTime.DaysInMonth(f.Year, f.Month)) return f.AddMonths(k);
        var m = new DateTime(f.Year, f.Month, 1).AddMonths(k);
        return new DateTime(m.Year, m.Month, DateTime.DaysInMonth(m.Year, m.Month));
    }

    /// <summary>The service fee for the payout month: pro rata by the days left, the start day included.</summary>
    public static decimal FirstMonthServiceFee(decimal monthlyFee, DateTime payout)
    {
        var dim = DateTime.DaysInMonth(payout.Year, payout.Month);
        return monthlyFee * (dim - payout.Day + 1) / dim;
    }

    /// <summary>The first days of the calendar months in (from, to].</summary>
    public static IEnumerable<DateTime> MonthStartsIn(DateTime from, DateTime to)
    {
        var m = new DateTime(from.Year, from.Month, 1).AddMonths(1);
        while (m <= to.Date)
        {
            yield return m;
            m = m.AddMonths(1);
        }
    }

    public static decimal Round(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}
