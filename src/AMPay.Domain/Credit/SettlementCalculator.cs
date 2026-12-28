using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Reporting;

namespace AMPay.Domain.Credit;

/// <summary>
/// Works out a settlement statement from the loan's schedule and payments (NCA s125):
/// unpaid principal, plus interest, fees and charges up to the settlement date - and nothing for
/// any period after it. No early-termination charge: these are small short-term agreements.
/// <para>
/// Settlement = (lent + fees + interest + insurance + costs) - payments + chargeable, where
/// "posted" charges are those of instalments due on or before the settlement date, and
/// "chargeable" ones are the period the date falls in: interest pro rata by day, that month's
/// service fee, VAT and insurance in full. Later instalments carry no interest, fee or insurance.
/// </para>
/// </summary>
public static class SettlementCalculator
{
    /// <summary>Delivery to expiry: the figure binds the lender for five business days (s113).</summary>
    public const int BindingBusinessDays = 5;

    public record Result(
        decimal AmountLent,
        decimal FeesLevied,
        decimal InterestAccrued,
        decimal InsuranceLevied,
        decimal PaymentsReceived,
        decimal OutstandingBalance,
        decimal ChargeableInterest,
        decimal ChargeableFees,
        decimal SettlementAmount,
        decimal ArrearsAmount,
        int InstalmentsTotal,
        int InstalmentsRemaining,
        /// <summary>Money already paid beyond what settles the loan (a refund), else 0.</summary>
        decimal Overpaid);

    public static Result Calculate(Loan loan, IEnumerable<LoanScheduleEntry> schedule,
        IEnumerable<LoanCollection> collections, DateTime settlementDate)
    {
        var d = settlementDate.Date;
        var entries = schedule.OrderBy(e => e.InstalmentNumber).ToList();
        var capital = entries.Sum(e => e.CapitalPortion);

        decimal postedInterest = 0, postedFees = 0, postedInsurance = 0;
        decimal accruedInterest = 0, accruedFees = 0;
        var periodStart = StartOf(loan, entries);

        foreach (var e in entries)
        {
            var due = e.DueDate.Date;
            if (due <= d)
            {
                postedInterest += e.InterestPortion;
                postedFees += e.ServiceFee + e.VatPortion;
                postedInsurance += e.CreditLifePremium;
            }
            else if (periodStart < d)
            {
                // The period the settlement date falls in: interest for the days used.
                var days = (due - periodStart).Days;
                var used = (d - periodStart).Days;
                accruedInterest += days <= 0 ? e.InterestPortion : Math.Round(e.InterestPortion * used / days, 2);
                accruedFees += e.ServiceFee + e.VatPortion + e.CreditLifePremium;
            }
            periodStart = due > periodStart ? due : periodStart;
        }

        var paid = collections.Where(c => c.Status == CollectionStatus.Successful).Sum(c => c.Amount);
        var lent = loan.Principal;
        var fees = Math.Round(capital - lent + postedFees, 2);   // capitalised initiation fee + posted fees
        var outstanding = lent + fees + postedInterest + postedInsurance - paid;
        var settlement = outstanding + accruedInterest + accruedFees;

        var arrears = entries
            .Where(e => e.DueDate.Date < d && e.PaidAmount < e.InstalmentTotal)
            .Sum(e => e.InstalmentTotal - e.PaidAmount);

        return new Result(
            AmountLent: lent,
            FeesLevied: fees,
            InterestAccrued: postedInterest,
            InsuranceLevied: postedInsurance,
            PaymentsReceived: paid,
            OutstandingBalance: Math.Max(0m, outstanding),
            ChargeableInterest: accruedInterest,
            ChargeableFees: accruedFees,
            SettlementAmount: Math.Max(0m, settlement),
            ArrearsAmount: arrears,
            InstalmentsTotal: entries.Count,
            InstalmentsRemaining: entries.Count(e => e.PaidAmount < e.InstalmentTotal),
            Overpaid: Math.Max(0m, -settlement));
    }

    /// <summary>Last payable day: five business days after delivery, never before the settlement date.</summary>
    public static DateTime ExpiresOn(DateTime deliveredSastDate, DateTime settlementDate)
    {
        var binding = SaPublicHolidays.AddBusinessDays(deliveredSastDate.Date, BindingBusinessDays);
        return settlementDate.Date > binding ? settlementDate.Date : binding;
    }

    /// <summary>
    /// When the settlement is paid: the instalments from the settlement date on are re-written to
    /// carry only what the statement charged (pro-rata interest and that month's fees for the
    /// current period, nothing after it), so the schedule's total equals the settlement and the
    /// payment clears it in the ordinary way.
    /// </summary>
    public static void ApplyToSchedule(Loan loan, IEnumerable<LoanScheduleEntry> schedule, DateTime settlementDate)
    {
        var d = settlementDate.Date;
        var entries = schedule.OrderBy(e => e.InstalmentNumber).ToList();
        var periodStart = StartOf(loan, entries);

        foreach (var e in entries)
        {
            var due = e.DueDate.Date;
            if (due > d)
            {
                if (periodStart < d)
                {
                    var days = (due - periodStart).Days;
                    var used = (d - periodStart).Days;
                    e.InterestPortion = days <= 0 ? e.InterestPortion : Math.Round(e.InterestPortion * used / days, 2);
                }
                else
                {
                    e.InterestPortion = 0m;
                    e.ServiceFee = 0m;
                    e.VatPortion = 0m;
                    e.CreditLifePremium = 0m;
                }
                e.InstalmentTotal = e.CapitalPortion + e.InterestPortion + e.ServiceFee + e.VatPortion + e.CreditLifePremium;
            }
            periodStart = due > periodStart ? due : periodStart;
        }
    }

    private static DateTime StartOf(Loan loan, List<LoanScheduleEntry> entries)
    {
        var start = loan.DisbursedUtc is { } paidOut ? Sast.DateOf(paidOut)
            : loan.AgreementDate?.Date
            ?? (entries.Count > 0 ? entries[0].DueDate.Date.AddMonths(-1) : DateTime.Today);
        return start;
    }
}
