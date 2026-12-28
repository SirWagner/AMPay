using AMPay.Domain.Entities;
using AMPay.Domain.Enums;

namespace AMPay.Domain.Credit;

/// <summary>
/// A lender's own charge settings: the items the charge notes leave to the lender, several of
/// them awaiting confirmation from the NCR or the insurer. Held on the tenant; the starting
/// values are the ones the notes give.
/// </summary>
public record LendingRules
{
    /// <summary>The day the 5%/3% count starts again. 1 January (awaiting NCR).</summary>
    public int YearStartMonth { get; init; } = 1;
    public int YearStartDay { get; init; } = 1;

    /// <summary>Earlier loans with this lender only count (awaiting NCR).</summary>
    public bool PriorLoansThisLenderOnly { get; init; } = true;

    /// <summary>Interest charged on the initiation fee. Off (awaiting NCR).</summary>
    public bool InterestOnInitiationFee { get; init; }

    /// <summary>The full initiation fee stays on early settlement (awaiting NCR). Off pro-rates it by days used.</summary>
    public bool KeepInitiationFeeOnSettlement { get; init; } = true;

    /// <summary>CPI for part of a month is charged for the full month (awaiting provider).</summary>
    public bool CpiFullMonthForPart { get; init; } = true;

    /// <summary>Service fee for each new calendar month after the final due date while the loan is open (awaiting NCR).</summary>
    public bool ServiceFeeAfterFinalDue { get; init; } = true;

    /// <summary>CPI after the final due date - only if the insurer confirms cover continues (awaiting provider).</summary>
    public bool CpiAfterFinalDue { get; init; }

    /// <summary>Supplementary registration as a developmental credit provider: off until the certificate arrives.</summary>
    public bool DevelopmentalCreditProvider { get; init; }

    /// <summary>Early termination charge on loans of R250 000 or more and home loans: up to three months' interest. Off.</summary>
    public bool EarlyTerminationCharge { get; init; }

    /// <summary>The CPI insurer: Universal, with Kepler as the fallback (awaiting provider).</summary>
    public string CpiProvider { get; init; } = "Universal";

    /// <summary>VAT-registered lenders add VAT to the initiation and service fees.</summary>
    public bool VatRegistered { get; init; }

    public static LendingRules Defaults { get; } = new();

    /// <summary>The start of the 5%/3% year that <paramref name="date"/> falls in.</summary>
    public DateTime YearStart(DateTime date)
    {
        var day = Math.Min(YearStartDay, DateTime.DaysInMonth(date.Year, YearStartMonth));
        var start = new DateTime(date.Year, YearStartMonth, day);
        if (start > date.Date)
        {
            var prev = date.Year - 1;
            start = new DateTime(prev, YearStartMonth, Math.Min(YearStartDay, DateTime.DaysInMonth(prev, YearStartMonth)));
        }
        return start;
    }
}

/// <summary>
/// Which package a loan belongs to. Short Term and Long Term overlap from R2 000 to R8 000, so
/// the amount and period decide, never the staff member.
/// </summary>
public static class PackageChooser
{
    public record Choice(CreditTier? Tier, string? Problem);

    /// <summary>The package kind for an amount and period, or why the combination is not allowed.</summary>
    public static Choice For(decimal amount, int months, RegulatoryCaps? caps = null)
    {
        caps ??= RegulatoryCaps.Statutory;
        if (amount <= 0 || months <= 0) return new(null, "Enter the amount and the number of months.");
        if (amount <= caps.ShortTermMaxPrincipal && months <= caps.ShortTermMaxMonths) return new(CreditTier.Regular, null);
        if (amount < 2_000m) return new(null, $"Below R2 000 a loan can run for at most {caps.ShortTermMaxMonths} months. Shorten the period.");
        if (amount <= 20_000m && months <= 12) return new(CreditTier.Gold, null);
        if (amount <= 20_000m) return new(null, "A Long Term Loan runs for at most 12 months. Shorten the period.");
        return new(null, "Loans above R20 000 are Business, Vehicle and Asset, or Home Loans, which are coming soon.");
    }

    /// <summary>What the package is called on screens and documents.</summary>
    public static string Label(CreditTier tier) => tier switch
    {
        CreditTier.Regular => "Short Term Loan",
        CreditTier.Gold => "Long Term Loan",
        CreditTier.Premium => "Business Loans",
        CreditTier.VehicleAsset => "Vehicle and Asset Finance",
        CreditTier.Home => "Home Loans",
        _ => tier.ToString()
    };
}
