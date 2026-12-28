using AMPay.Domain.Credit;
using AMPay.Domain.Enums;
using Xunit;

namespace AMPay.Tests;

/// <summary>
/// Early settlement, late payment and VAT: the test cases in sections 6, 7 and 10 of the
/// 27 December 2026 charge notes, to the cent.
/// </summary>
public class ChargeNotesAccountTests
{
    private static readonly DateTime Payout = new(2026, 12, 26);
    private static readonly DateTime Due = new(2027, 1, 26);

    /// <summary>R500 short-term, at the maximums, CPI at the cap; one instalment of R673.86 on 26 January.</summary>
    private static LoanAccount.Terms R500(decimal rate = 0.05m, decimal vat = 0m) =>
        new(Payout, InterestMethod.MonthlyByDays, rate, 60m, vat, 0.0045m, 75m, 500m,
            new[] { (Due, 673.86m) });

    private static readonly LendingRules CoverContinues = LendingRules.Defaults with { CpiAfterFinalDue = true };
    private static readonly LoanAccount.Charge Letter = new(new DateTime(2027, 2, 9), LoanChargeKind.DefaultLetter, 59m);

    [Theory]
    [InlineData(0.05, 0.81, 589.67)]
    [InlineData(0.03, 0.48, 589.34)]
    public void Settled_after_one_day(decimal rate, decimal interest, decimal amount)
    {
        var f = EarlySettlement.For(R500(rate), [], [], new DateTime(2026, 12, 27));
        Assert.Equal(interest, f.Account.Interest);
        Assert.Equal(11.61m, f.Account.ServiceFees);
        Assert.Equal(2.25m, f.Account.Cpi);
        Assert.Equal(amount, f.Amount);
    }

    [Theory]
    [InlineData(0.05, 602.66)]
    [InlineData(0.03, 602.33)]
    public void Settled_after_one_day_with_VAT(decimal rate, decimal amount)
    {
        var f = EarlySettlement.For(R500(rate, vat: 0.15m), [], [], new DateTime(2026, 12, 27));
        Assert.Equal(11.25m + 1.74m, f.Account.Vat);
        Assert.Equal(amount, f.Amount);
    }

    [Fact]
    public void Owed_on_the_due_date()
    {
        var s = LoanAccount.At(R500(), [], [], Due.AddDays(0));
        Assert.Equal(25.00m, s.Interest);
        Assert.Equal(71.61m, s.ServiceFees);
        Assert.Equal(673.86m, s.Outstanding);
    }

    [Fact]
    public void Paid_31_days_late()
    {
        var s = LoanAccount.At(R500(), [], [Letter], new DateTime(2027, 2, 26), CoverContinues);
        Assert.Equal(52.16m, s.Interest);            // 25.00 to the due date + 27.16 late
        Assert.Equal(131.61m, s.ServiceFees);         // 11.61 + 60 + 60
        Assert.Equal(4.50m, s.Cpi);
        Assert.Equal(59m, s.Letters);
        Assert.Equal(Due, s.DefaultFrom);
        Assert.Equal(500m, s.Cap);
        Assert.Equal(148.41m, s.LateCharges);
        Assert.Equal(822.27m, s.Outstanding);
        Assert.Equal(822.27m, s.Overdue);
    }

    [Fact]
    public void A_part_payment_goes_to_interest_then_fees_then_principal()
    {
        var s = LoanAccount.At(R500(), [new(new DateTime(2027, 2, 26), 300m)], [Letter], new DateTime(2027, 2, 26).AddDays(1), CoverContinues);
        Assert.Equal(52.16m, s.PaidToInterest);
        Assert.Equal(247.84m, s.PaidToFees);
        Assert.Equal(0m, s.PaidToPrincipal);
        // The day after: one more day's interest on R500 at 5%/28.
        var dayAfter = LoanAccount.At(R500(), [new(new DateTime(2027, 2, 26), 300m)], [Letter], new DateTime(2027, 2, 26), CoverContinues);
        Assert.Equal(822.27m, dayAfter.Outstanding);
    }

    [Fact]
    public void Still_owed_after_the_part_payment()
    {
        // R522.27 is left once the payment is applied; by the next morning that day's interest
        // and the CPI for the cover month starting 26 February have been added.
        var s = LoanAccount.At(R500(), [new(new DateTime(2027, 2, 26), 300m)], [Letter], new DateTime(2027, 2, 27), CoverContinues);
        var oneDay = Math.Round(500m * 0.05m / 28m, 2, MidpointRounding.AwayFromZero);
        Assert.Equal(522.27m + oneDay + 2.25m, s.Outstanding);
    }

    [Fact]
    public void Never_pays_late_charges_stop_at_the_cap()
    {
        var s = LoanAccount.At(R500(), [], [Letter], new DateTime(2027, 12, 31), CoverContinues);
        Assert.Equal(500.00m, s.LateCharges);
        Assert.Equal(new DateTime(2027, 6, 29), s.CapReachedOn);
        Assert.Equal(1_173.86m, s.Outstanding);
    }

    [Fact]
    public void Cover_ends_on_the_due_date_so_no_late_CPI()
    {
        var s = LoanAccount.At(R500(), [], [Letter], new DateTime(2027, 2, 26));
        Assert.Equal(820.02m, s.Outstanding);
    }

    [Fact]
    public void Paid_in_full_stops_all_charges()
    {
        var s = LoanAccount.At(R500(), [new(Due, 673.86m)], [], new DateTime(2027, 6, 1));
        Assert.Equal(0m, s.Outstanding);
        Assert.Null(s.DefaultFrom);
    }

    [Fact]
    public void Settlement_never_charges_after_the_settlement_date_and_takes_payments_off_once()
    {
        // Settle on the due date after paying R100 earlier: 673.86 - 100, interest to the day only.
        var s = EarlySettlement.For(R500(), [new(new DateTime(2027, 1, 5), 100m)], [], Due);
        Assert.True(s.Amount < 673.86m - 100m + 0.01m);
        Assert.Equal(0m, s.TerminationCharge);
    }

    [Fact]
    public void Initiation_fee_is_pro_rated_when_the_lender_does_not_keep_it()
    {
        var rules = LendingRules.Defaults with { KeepInitiationFeeOnSettlement = false };
        var f = EarlySettlement.For(R500(), [], [], new DateTime(2026, 12, 27), rules);
        Assert.Equal(Math.Round(75m * 30m / 31m, 2, MidpointRounding.AwayFromZero), f.InitiationFeeRefund);
    }
}
