using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Infrastructure.Credit;

/// <summary>
/// One view of what a loan owes today, for both pricing versions: version 2 loans (by the day,
/// from the 27 December 2026 notes) through <see cref="LoanAccount"/>, earlier loans from their
/// schedule. The loan page, the ledger, settlement and the client messages all read it.
/// </summary>
public static class LoanAccounts
{
    public record View(
        decimal Outstanding,
        decimal Overdue,
        decimal UnpaidPrincipal,
        decimal UnpaidInterest,
        decimal UnpaidFees,
        decimal UnpaidInsurance,
        DateTime? DefaultFrom,
        decimal? Cap,
        decimal LateCharges,
        DateTime? CapReachedOn,
        /// <summary>The next unpaid instalment on or after today, for reminders.</summary>
        LoanScheduleEntry? NextDue,
        /// <summary>The oldest unpaid instalment before today.</summary>
        LoanScheduleEntry? OldestMissed,
        LoanAccount.State? Detail);

    public static LendingRules RulesFor(Tenant t) => new()
    {
        YearStartMonth = t.YearStartMonth,
        YearStartDay = t.YearStartDay,
        PriorLoansThisLenderOnly = t.PriorLoansThisLenderOnly,
        InterestOnInitiationFee = t.InterestOnInitiationFee,
        KeepInitiationFeeOnSettlement = t.KeepInitiationFeeOnSettlement,
        CpiFullMonthForPart = t.CpiFullMonthForPart,
        ServiceFeeAfterFinalDue = t.ServiceFeeAfterFinalDue,
        CpiAfterFinalDue = t.CpiAfterFinalDue,
        DevelopmentalCreditProvider = t.DevelopmentalCreditProvider,
        EarlyTerminationCharge = t.EarlyTerminationCharge,
        CpiProvider = t.CpiProvider,
        VatRegistered = t.VatRegistered
    };

    /// <summary>The terms a version 2 loan was agreed on, from what is saved on it.</summary>
    public static LoanAccount.Terms TermsFor(Loan loan) => new(
        PayoutDate: loan.DisbursedUtc is { } paid ? Sast.DateOf(paid) : (loan.AgreementDate ?? DateTime.Today).Date,
        Method: loan.InterestMethod,
        MonthlyRate: loan.MonthlyInterestRate,
        ServiceFee: loan.MonthlyServiceFee,
        VatRate: loan.VatRate,
        CpiRate: loan.CreditLifeRate,
        InitiationFee: loan.InitiationFee,
        Principal: loan.Principal + loan.FuneralCover + loan.ThirdPartyPayment,
        Instalments: loan.Schedule.OrderBy(s => s.InstalmentNumber).Select(s => (s.DueDate.Date, s.InstalmentTotal)).ToList(),
        InterestOnInitiationFee: loan.CapitalisedAmount > loan.Principal + loan.FuneralCover + loan.ThirdPartyPayment + 0.005m);

    public static IEnumerable<LoanAccount.Payment> PaymentsFor(Loan loan) =>
        loan.Collections.Where(c => c.Status == CollectionStatus.Successful)
            .Select(c => new LoanAccount.Payment(Sast.DateOf(c.ReceivedUtc ?? c.CreatedUtc), c.Amount));

    public static IEnumerable<LoanAccount.Charge> ChargesFor(IEnumerable<LoanCharge> charges) =>
        charges.Select(c => new LoanAccount.Charge(c.ChargeDate.Date, c.Kind, c.Amount));

    /// <summary>The account at the start of <paramref name="asOf"/>. Needs Schedule and Collections loaded.</summary>
    public static View For(Loan loan, IEnumerable<LoanCharge> charges, LendingRules rules, DateTime asOf)
    {
        var today = asOf.Date;
        var rows = loan.Schedule.OrderBy(s => s.InstalmentNumber).ToList();
        var nextDue = rows.FirstOrDefault(r => r.DueDate.Date >= today && r.PaidAmount < r.InstalmentTotal);
        var oldestMissed = rows.FirstOrDefault(r => r.DueDate.Date < today && r.PaidAmount < r.InstalmentTotal - 0.005m);

        if (loan.PricingVersion >= 2 && loan.DisbursedUtc is not null)
        {
            // A day past the last payment so a payment made today counts.
            var s = LoanAccount.At(TermsFor(loan), PaymentsFor(loan), ChargesFor(charges), today.AddDays(1), rules);
            var start = LoanAccount.At(TermsFor(loan), PaymentsFor(loan), ChargesFor(charges), today, rules);
            return new View(s.Outstanding, start.Overdue, s.UnpaidPrincipal, s.UnpaidInterest, s.UnpaidFees - s.UnpaidCpi, s.UnpaidCpi,
                start.DefaultFrom, start.Cap, start.LateCharges, start.CapReachedOn, nextDue, oldestMissed, s);
        }

        // Earlier loans: the schedule is the account.
        var outstanding = LoanLedger.Outstanding(rows);
        var overdue = rows.Where(r => r.DueDate.Date < today).Sum(r => Math.Max(0m, r.InstalmentTotal - r.PaidAmount));
        decimal p = 0, i = 0, f = 0, c = 0;
        foreach (var r in rows)
        {
            // Within each instalment the money paid goes to interest, then fees, then insurance, then capital.
            var left = r.PaidAmount;
            decimal Take(decimal part) { var x = Math.Min(part, left); left -= x; return part - x; }
            i += Take(r.InterestPortion);
            f += Take(r.ServiceFee + r.VatPortion + r.InitiationFeePortion);
            c += Take(r.CreditLifePremium);
            p += Take(r.CapitalPortion);
        }
        return new View(outstanding, overdue, p, i, f, c, oldestMissed?.DueDate.Date, null, 0m, null, nextDue, oldestMissed, null);
    }

    /// <summary>Loads what <see cref="For"/> needs and works out the account.</summary>
    public static async Task<View> ForAsync(AppDbContext db, Loan loan, DateTime asOf, CancellationToken ct = default)
    {
        var entry = db.Entry(loan);
        if (entry.State != EntityState.Detached)
        {
            if (!entry.Collection(l => l.Schedule).IsLoaded) await entry.Collection(l => l.Schedule).LoadAsync(ct);
            if (!entry.Collection(l => l.Collections).IsLoaded) await entry.Collection(l => l.Collections).LoadAsync(ct);
        }
        var charges = await db.LoanCharges.AsNoTracking().Where(c => c.LoanId == loan.Id).ToListAsync(ct);
        var tenant = await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == loan.TenantId, ct);
        return For(loan, charges, RulesFor(tenant), asOf);
    }

    /// <summary>"Principal R500.00; interest R52.16; fees R265.61; insurance R4.50" - the default notice's breakdown.</summary>
    public static string Breakdown(View v) =>
        $"Principal {Money(v.UnpaidPrincipal)}; interest {Money(v.UnpaidInterest)}; fees {Money(v.UnpaidFees)}; insurance {Money(v.UnpaidInsurance)}";

    /// <summary>R1,173.86, as the letters print amounts.</summary>
    public static string Money(decimal v) => "R" + v.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
}
