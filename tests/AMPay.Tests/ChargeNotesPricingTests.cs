using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using Xunit;

namespace AMPay.Tests;

/// <summary>
/// The test values in the 27 December 2026 charge notes, sections 5 and 10, to the cent.
/// </summary>
public class ChargeNotesPricingTests
{
    private static readonly LoanPricingService Engine = new();

    /// <summary>Short Term at the maximums, before VAT: 5% (or 3%), R60 service fee, CPI at the cap.</summary>
    private static CreditPackage ShortTermAtMax() => new()
    {
        Tier = CreditTier.Regular, Name = "Short Term Loan",
        MonthlyInterestRate = 0.05m, MonthlyServiceFee = 60m, InitiationFeeRate = 0.15m, CreditLifeRate = 0.0045m,
        MinLoanAmount = 500m, MaxLoanAmount = 8_000m, MinTermMonths = 1, MaxTermMonths = 6
    };

    private static LoanQuote Quote(CreditPackage p, decimal principal, int n, DateTime payout, DateTime firstDue,
        int prior = 0, bool vat = false) =>
        Engine.Quote(new LoanQuoteRequest(principal, n, firstDue)
        {
            PayoutDate = payout, PriorShortTermLoansThisYear = prior, VatRegistered = vat
        }, p);

    [Theory]
    [InlineData(300, 45.00)]
    [InlineData(500, 75.00)]
    [InlineData(1000, 150.00)]
    [InlineData(1300, 195.00)]
    [InlineData(2000, 265.00)]
    [InlineData(5000, 565.00)]
    [InlineData(8000, 865.00)]
    public void Initiation_fee_maximum(decimal principal, decimal expected) =>
        Assert.Equal(expected, Math.Round(RegulatoryCaps.Statutory.MaximumInitiationFee(principal), 2));

    [Fact]
    public void Loan_A_first_of_the_year_29_days()
    {
        var q = Quote(ShortTermAtMax(), 500m, 1, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30));
        Assert.Equal(24.17m, q.TotalInterest);
        Assert.Equal(75.00m, q.InitiationFee);
        Assert.Equal(60.00m, q.TotalServiceFees);
        Assert.Equal(2.25m, q.TotalCreditLife);
        Assert.Equal(661.42m, q.TotalRepayable);
    }

    [Fact]
    public void Loan_B_later_loan_same_year_30_days()
    {
        var q = Quote(ShortTermAtMax(), 2_000m, 1, new DateTime(2027, 6, 10), new DateTime(2027, 7, 10), prior: 1);
        Assert.Equal(0.03m, q.MonthlyInterestRate);
        Assert.Equal(59.42m, q.TotalInterest);
        Assert.Equal(265.00m, q.InitiationFee);
        Assert.Equal(102.00m, q.TotalServiceFees);
        Assert.Equal(9.00m, q.TotalCreditLife);
        Assert.Equal(2_435.42m, q.TotalRepayable);
    }

    [Fact]
    public void Three_instalments_pay_interest_then_fees_then_principal()
    {
        var q = Quote(ShortTermAtMax(), 2_000m, 3, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30));
        Assert.All(q.Schedule, r => Assert.Equal(892.52m, r.InstalmentTotal));

        var r1 = q.Schedule[0];
        Assert.Equal(96.67m, r1.InterestPortion);
        Assert.Equal(334.00m, r1.ServiceFee + r1.CreditLifePremium + r1.InitiationFeePortion + r1.VatPortion);
        Assert.Equal(461.85m, r1.CapitalPortion);
        Assert.Equal(1_538.15m, r1.ClosingBalance);

        var r2 = q.Schedule[1];
        Assert.Equal(new DateTime(2027, 5, 31), r2.DueDate);
        Assert.Equal(76.99m, r2.InterestPortion);
        Assert.Equal(66.92m, r2.ServiceFee + r2.CreditLifePremium);
        Assert.Equal(748.61m, r2.CapitalPortion);

        var r3 = q.Schedule[2];
        Assert.Equal(39.43m, r3.InterestPortion);
        Assert.Equal(63.55m, r3.ServiceFee + r3.CreditLifePremium);
        Assert.Equal(789.54m, r3.CapitalPortion);
        Assert.Equal(0m, r3.ClosingBalance);

        Assert.Equal(2_677.56m, q.TotalRepayable);
        Assert.Equal(213.09m, q.TotalInterest);
    }

    [Fact]
    public void Repeat_loan_rate_is_reduced_to_three_percent()
    {
        var q = Quote(ShortTermAtMax(), 500m, 1, new DateTime(2027, 2, 5), new DateTime(2027, 3, 5), prior: 1);
        Assert.Equal(0.03m, q.MonthlyInterestRate);
    }

    // ---- Section 10: the longer packages, with VAT, CPI at the cap ----

    private static CreditPackage LongPackage(CreditTier tier, decimal monthlyRate, decimal feeExVat, decimal max, int months,
        decimal margin, decimal cpi = 0.0045m, decimal? initBase = null, decimal? initThreshold = null, decimal? initMax = null) => new()
    {
        Tier = tier, Name = tier.ToString(),
        MonthlyInterestRate = monthlyRate, MonthlyServiceFee = feeExVat, InitiationFeeRate = 0.15m, CreditLifeRate = cpi,
        MinLoanAmount = 2_000m, MaxLoanAmount = max, MinTermMonths = 1, MaxTermMonths = months, RepoMargin = margin,
        InitiationFeeBase = initBase, InitiationFeeThreshold = initThreshold, InitiationFeeMax = initMax
    };

    [Fact]
    public void Long_Term_largest_loan()
    {
        var p = LongPackage(CreditTier.Gold, 0.0235m, 13.91m, 20_000m, 12, 0.21m);
        var q = Quote(p, 20_000m, 12, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), vat: true);

        var r1 = q.Schedule[0];
        Assert.Equal(448.11m, r1.InterestPortion);
        Assert.Equal(1_313.50m, r1.InitiationFeePortion + r1.ServiceFee + r1.VatPortion + r1.CreditLifePremium);
        Assert.Equal(355.78m, r1.CapitalPortion);
        var r2 = q.Schedule[1];
        Assert.Equal(470.49m, r2.InterestPortion);
        Assert.Equal(104.40m, r2.ServiceFee + r2.VatPortion + r2.CreditLifePremium);
        Assert.Equal(1_542.50m, r2.CapitalPortion);

        Assert.Equal(2_117.39m, q.BaseInstalment);
        Assert.Equal(2_117.38m, q.FinalInstalment);
        Assert.Equal(3_364.16m, q.TotalInterest);
        Assert.Equal(1_207.50m, q.InitiationFee + Math.Round(q.InitiationFee * 0.15m, 2));
        Assert.Equal(192.00m, q.TotalServiceFees + q.Schedule.Sum(r => r.VatPortion) - Math.Round(q.InitiationFee * 0.15m, 2));
        Assert.Equal(645.01m, q.TotalCreditLife);
        Assert.Equal(25_408.67m, q.TotalRepayable);
    }

    [Fact]
    public void Business_largest_loan()
    {
        var p = LongPackage(CreditTier.Premium, 0.0235m, 60m, 250_000m, 36, 0.21m);
        var q = Quote(p, 250_000m, 36, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), vat: true);
        Assert.Equal(11_233.50m, q.BaseInstalment);
        Assert.Equal(11_233.16m, q.FinalInstalment);
        Assert.Equal(126_501.31m, q.TotalInterest);
        Assert.Equal(24_212.85m, q.TotalCreditLife);
        Assert.Equal(404_405.66m, q.TotalRepayable);
    }

    [Fact]
    public void Vehicle_and_asset_largest_loan()
    {
        var p = LongPackage(CreditTier.VehicleAsset, 0.0202m, 60m, 300_000m, 60, 0.17m);
        var q = Quote(p, 300_000m, 60, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), vat: true);
        Assert.Equal(9_747.75m, q.BaseInstalment);
        Assert.Equal(9_746.78m, q.FinalInstalment);
        Assert.Equal(228_608.89m, q.TotalInterest);
        Assert.Equal(50_907.64m, q.TotalCreditLife);
        Assert.Equal(584_864.03m, q.TotalRepayable);
    }

    [Fact]
    public void Home_largest_loan()
    {
        var p = LongPackage(CreditTier.Home, 0.016m, 60m, 500_000m, 240, 0.12m, cpi: 0.002m,
            initBase: 1_100m, initThreshold: 10_000m, initMax: 5_250m);
        var q = Quote(p, 500_000m, 240, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), vat: true);
        Assert.Equal(5_250m, q.InitiationFee);
        Assert.Equal(9_285.12m, q.BaseInstalment);
        Assert.Equal(9_253.92m, q.FinalInstalment);
        Assert.Equal(1_516_373.78m, q.TotalInterest);
        Assert.Equal(189_426.32m, q.TotalCreditLife);
        Assert.Equal(2_228_397.60m, q.TotalRepayable);
    }

    [Fact]
    public void Long_term_rate_above_repo_plus_margin_blocks_the_loan()
    {
        var p = LongPackage(CreditTier.Gold, 0.025m, 13.91m, 20_000m, 12, 0.21m); // 30% a year > 28.25%
        Assert.Throws<InvalidOperationException>(() =>
            Quote(p, 10_000m, 12, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), vat: true));
    }

    [Fact]
    public void Coming_soon_package_cannot_be_quoted()
    {
        var p = LongPackage(CreditTier.Home, 0.016m, 60m, 500_000m, 240, 0.12m);
        p.ComingSoon = true;
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Quote(p, 200_000m, 240, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30)));
    }

    [Theory]
    [InlineData(5_000, 6, CreditTier.Regular)]
    [InlineData(500, 1, CreditTier.Regular)]
    [InlineData(5_000, 7, CreditTier.Gold)]
    [InlineData(12_000, 3, CreditTier.Gold)]
    [InlineData(20_000, 12, CreditTier.Gold)]
    public void Package_is_chosen_by_amount_and_period(decimal amount, int months, CreditTier expected) =>
        Assert.Equal(expected, PackageChooser.For(amount, months).Tier);

    [Theory]
    [InlineData(1_500, 7)]
    [InlineData(15_000, 13)]
    [InlineData(25_000, 12)]
    public void Package_not_allowed(decimal amount, int months) =>
        Assert.NotNull(PackageChooser.For(amount, months).Problem);
}
