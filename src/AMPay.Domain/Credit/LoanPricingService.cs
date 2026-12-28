using AMPay.Domain.Entities;
using AMPay.Domain.Enums;

namespace AMPay.Domain.Credit;

/// <summary>
/// Loan pricing under the National Credit Act, as set out in the 27 December 2026 charge notes,
/// with the cost elements laid out as the credit agreement prints them (a-l).
/// <list type="number">
/// <item>Interest runs by the day on the unpaid principal: Short Term Loans at the monthly rate
/// over the days in each month, the other kinds at the yearly rate over 365.</item>
/// <item>The initiation fee is its own line, owed from payout and not capitalised: no interest
/// runs on it unless the lender's setting says so (awaiting NCR).</item>
/// <item>The service fee is charged per calendar month: pro rata by days in the payout month,
/// then in full for every later month up to and including the final one.</item>
/// <item>Credit protection (CPI) is charged per instalment period on the principal left at its start.</item>
/// <item>VAT goes on the initiation and service fees of a VAT-registered lender, never on interest or CPI.</item>
/// <item>Each payment goes to interest, then fees and CPI, then principal. Instalments are level;
/// the last is slightly smaller to take up the rounding.</item>
/// <item>A Short Term rate above the 5%/3% ceiling is reduced to it with a notice. A long-term
/// rate above repo plus the margin for its kind blocks the loan. An override above a cap is refused.</item>
/// </list>
/// </summary>
public class LoanPricingService : ILoanPricingService
{
    /// <summary>The only tolerance above a cap: a cent, for rounding.</summary>
    public const decimal CapTolerance = 0.01m;

    /// <summary>The developmental-credit margin and initiation fee formula, with the supplementary registration.</summary>
    public const decimal DevelopmentalRepoMargin = 0.27m;

    public LoanQuote Quote(LoanQuoteRequest request, CreditPackage package)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(package);

        if (package.ComingSoon)
            throw new ArgumentOutOfRangeException(nameof(package), $"{package.Name} is coming soon and cannot be quoted yet.");
        if (request.Principal <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "The principal must be positive.");
        if (request.NumberOfInstalments <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "A loan needs at least one instalment.");
        if (request.Principal < package.MinLoanAmount || request.Principal > package.MaxLoanAmount)
            throw new ArgumentOutOfRangeException(nameof(request),
                $"{package.Name} lends between {Money(package.MinLoanAmount)} and {Money(package.MaxLoanAmount)}.");
        if (request.NumberOfInstalments < package.MinTermMonths || request.NumberOfInstalments > package.MaxTermMonths)
            throw new ArgumentOutOfRangeException(nameof(request),
                $"{package.Name} runs over {package.MinTermMonths} to {package.MaxTermMonths} months.");
        if (request.FuneralCover < 0 || request.ThirdPartyPayment < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Optional amounts cannot be negative.");

        var caps = request.Caps ?? RegulatoryCaps.Statutory;
        var rules = request.Rules ?? LendingRules.Defaults;
        var n = request.NumberOfInstalments;
        var shortTerm = caps.IsShortTerm(request.Principal, n);
        var method = package.InterestMethod;
        var overrides = request.Override;
        var notices = new List<string>();

        if (method == InterestMethod.MonthlyByDays && !shortTerm)
            throw new ArgumentOutOfRangeException(nameof(request),
                $"{package.Name} is for short-term credit: up to {Money(caps.ShortTermMaxPrincipal)} over at most {caps.ShortTermMaxMonths} months.");

        var firstDue = request.FirstCollectionDate.Date;
        var payout = (request.PayoutDate ?? request.AgreementDate ?? firstDue.AddMonths(-1)).Date;
        if (firstDue <= payout)
            throw new ArgumentOutOfRangeException(nameof(request), "The first instalment must fall after the payout date.");

        // ---- Interest ----

        decimal rate, ceiling;
        if (method == InterestMethod.MonthlyByDays)
        {
            ceiling = request.PriorShortTermLoansThisYear > 0 ? caps.ShortTermRepeatLoanMonthlyRate : caps.ShortTermFirstLoanMonthlyRate;
            rate = Pick(overrides?.MonthlyInterestRate, package.MonthlyInterestRate, ceiling, "Interest", notices,
                v => v.ToString("P2") + " per month",
                whatFor: request.PriorShortTermLoansThisYear > 0 ? " (a later short-term loan this calendar year)" : " (the first short-term loan this calendar year)");
        }
        else
        {
            var margin = package.Tier == CreditTier.Premium && rules.DevelopmentalCreditProvider ? DevelopmentalRepoMargin : package.RepoMargin;
            var annualMax = caps.RepoRate + margin;
            ceiling = annualMax / 12m;
            var asked = overrides?.MonthlyInterestRate ?? package.MonthlyInterestRate;
            if (asked < 0) throw new ArgumentOutOfRangeException(nameof(request), "Interest cannot be negative.");
            if (asked * 12m > annualMax + 0.00001m)
                throw new InvalidOperationException(
                    $"{package.Name} charges {asked * 12m:P2} a year, above the legal maximum of {annualMax:P2} " +
                    $"(repo rate {caps.RepoRate:P2} plus {margin:P0}). Lower the package rate before quoting.");
            rate = asked;
        }

        // ---- Credit protection (CPI) ----

        var cpiCap = package.Tier == CreditTier.Home ? Math.Min(0.002m, caps.CreditLifeMonthlyRateMax) : caps.CreditLifeMonthlyRateMax;
        var cpiRate = package.CreditLifeRate;
        if (cpiRate > cpiCap)
        {
            throw new InvalidOperationException(
                $"The CPI premium of {Money(cpiRate * 1000m)} per R1 000 a month is above the maximum of {Money(cpiCap * 1000m)}. " +
                "The loan is blocked until the premium is corrected.");
        }

        // ---- Fees (before VAT) ----

        var serviceFee = Round(Pick(overrides?.MonthlyServiceFee, package.MonthlyServiceFee, caps.MonthlyServiceFeeMax,
            "Service fee", notices, Money, suffix: " per month before VAT"));

        var developmental = package.Tier == CreditTier.Premium && rules.DevelopmentalCreditProvider;
        var initiationMax = Round(caps.MaximumInitiationFee(request.Principal,
            developmental ? 275m : package.InitiationFeeBase,
            package.InitiationFeeThreshold,
            developmental ? 2_600m : package.InitiationFeeMax));
        var initiationFee = Round(Pick(overrides?.InitiationFee, Round(request.Principal * package.InitiationFeeRate), initiationMax,
            "Initiation fee", notices, Money, suffix: $" before VAT for a principal of {Money(request.Principal)}"));

        var vatRate = request.VatRegistered ? caps.VatRate : 0m;
        var initiationVat = Round(initiationFee * vatRate);

        // ---- What is financed ----

        var totalLoanAmount = Round(request.Principal + request.FuneralCover + request.ThirdPartyPayment); // (d)
        var terms = new Terms(payout, firstDue, n, method, rate, cpiRate, serviceFee, vatRate, initiationFee, initiationVat,
            totalLoanAmount, rules.InterestOnInitiationFee);

        var instalment = LevelInstalment(terms);
        var schedule = Run(terms, instalment, out _);

        var totalInterest = schedule.Sum(r => r.InterestPortion);
        var totalServiceFees = schedule.Sum(r => r.ServiceFee);
        var totalCreditLife = schedule.Sum(r => r.CreditLifePremium);
        var totalVat = schedule.Sum(r => r.VatPortion);
        var totalRepayable = schedule.Sum(r => r.InstalmentTotal);                                         // (g)
        var totalCostOfCredit = Round(totalCreditLife + initiationFee + totalServiceFees + totalInterest + totalVat); // (e)

        if (totalRepayable != totalLoanAmount + totalCostOfCredit)
            throw new InvalidOperationException("The cost of credit does not add up to the total repayable."); // g = d + e, to the cent

        return new LoanQuote
        {
            Principal = Round(request.Principal),
            NumberOfInstalments = n,
            ProductType = shortTerm ? "Short-term Credit Transaction" : "Unsecured Credit Transaction",
            InterestMethod = method,
            AnnualInterestRate = rate * 12m,
            PayoutDate = payout,
            PricingVersion = 2,

            MonthlyInterestRate = rate,
            MonthlyServiceFee = serviceFee,
            CreditLifeRate = cpiRate,

            InitiationFee = initiationFee,
            CapitalisedAmount = terms.OpeningBalance,

            BaseInstalment = instalment,
            FirstInstalment = schedule[0].InstalmentTotal,
            FinalInstalment = schedule[^1].InstalmentTotal,

            TotalInterest = Round(totalInterest),
            TotalServiceFees = Round(totalServiceFees),
            TotalCreditLife = Round(totalCreditLife),
            TotalRepayable = Round(totalRepayable),
            TotalCostOfCredit = totalCostOfCredit,

            FuneralCover = Round(request.FuneralCover),
            ThirdPartyPayment = Round(request.ThirdPartyPayment),
            TotalLoanAmount = totalLoanAmount,
            TotalVat = Round(totalVat),
            VatRate = vatRate,
            PenaltyMonthlyRate = rate,
            CreditCostMultiple = Math.Round(totalRepayable / totalLoanAmount, 2, MidpointRounding.AwayFromZero),
            InterestCeiling = ceiling,
            AppliedOverride = overrides,

            Schedule = schedule,
            Notices = notices
        };
    }

    /// <summary>Everything one schedule run needs.</summary>
    private sealed record Terms(
        DateTime Payout, DateTime FirstDue, int N, InterestMethod Method, decimal Rate, decimal CpiRate,
        decimal ServiceFee, decimal VatRate, decimal InitiationFee, decimal InitiationVat,
        decimal TotalLoanAmount, bool InterestOnInitiationFee)
    {
        /// <summary>The balance interest runs on at payout.</summary>
        public decimal OpeningBalance => InterestOnInitiationFee ? TotalLoanAmount + InitiationFee + InitiationVat : TotalLoanAmount;
    }

    /// <summary>
    /// The smallest level instalment (to the cent) that brings the loan to zero by the last due
    /// date; the last instalment is what is left, never more than the level one.
    /// </summary>
    private static decimal LevelInstalment(Terms t)
    {
        if (t.N == 1) return Run(t, 0m, out _)[0].InstalmentTotal;

        long lo = 0, hi = (long)((t.OpeningBalance + t.InitiationFee + t.InitiationVat) * 100m) + 1;
        // Grow the upper bound until it clears the loan.
        while (Final(t, hi / 100m) > hi / 100m) hi *= 2;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (Final(t, mid / 100m) <= mid / 100m) hi = mid; else lo = mid + 1;
        }
        return hi / 100m;
    }

    private static decimal Final(Terms t, decimal instalment)
    {
        try { return Run(t, instalment, out _)[^1].InstalmentTotal; }
        catch (InvalidOperationException) { return decimal.MaxValue; }
    }

    /// <summary>
    /// Runs the schedule at a level instalment: interest by the day, fees as they fall due, each
    /// payment to interest, then fees and CPI, then principal. The last instalment clears what is left.
    /// </summary>
    private static List<ScheduleRow> Run(Terms t, decimal instalment, out decimal unused)
    {
        unused = 0m;
        var rows = new List<ScheduleRow>(t.N);
        var balance = t.OpeningBalance;

        // Fees owed and not yet paid, in the order they are paid off.
        decimal initEx = t.InterestOnInitiationFee ? 0m : t.InitiationFee;
        decimal initVat = t.InterestOnInitiationFee ? 0m : t.InitiationVat;
        decimal svcEx = 0m, svcVat = 0m, cpi = 0m;

        var from = t.Payout;
        for (var k = 0; k < t.N; k++)
        {
            var due = DayCount.DueDate(t.FirstDue, k);
            var opening = balance;

            var interest = Round(DayCount.Interest(balance, t.Rate, t.Method, from, due));

            var fee = 0m;
            if (k == 0) fee += Round(DayCount.FirstMonthServiceFee(t.ServiceFee, t.Payout));
            foreach (var _ in DayCount.MonthStartsIn(from, due)) fee += t.ServiceFee;
            svcEx += fee;
            svcVat += Round(fee * t.VatRate);
            cpi += Round(balance * t.CpiRate);

            var last = k == t.N - 1;
            var feesOwed = initEx + initVat + svcEx + svcVat + cpi;
            var pay = last ? interest + feesOwed + balance : instalment;

            if (pay < interest)
                throw new InvalidOperationException(
                    "At this rate and term the instalment does not cover the interest. Shorten the term or reduce the principal.");

            var left = pay - interest;
            decimal Take(ref decimal owed) { var x = Math.Min(owed, left); owed -= x; left -= x; return x; }
            var paidInitEx = Take(ref initEx);
            var paidInitVat = Take(ref initVat);
            var paidSvcEx = Take(ref svcEx);
            var paidSvcVat = Take(ref svcVat);
            var paidCpi = Take(ref cpi);
            var capital = Math.Min(left, balance);
            balance -= capital;
            if (!last && left > capital) unused += left - capital;

            rows.Add(new ScheduleRow(
                InstalmentNumber: k + 1,
                DueDate: due,
                OpeningBalance: opening,
                InterestPortion: interest,
                CapitalPortion: capital,
                ServiceFee: paidSvcEx,
                CreditLifePremium: paidCpi,
                InstalmentTotal: Round(interest + paidInitEx + paidInitVat + paidSvcEx + paidSvcVat + paidCpi + capital),
                ClosingBalance: balance,
                VatPortion: paidInitVat + paidSvcVat,
                InitiationFeePortion: paidInitEx));

            from = due;
        }
        return rows;
    }

    /// <summary>
    /// The override when one is given (refused above the cap), otherwise the package figure
    /// (reduced to the cap with a notice).
    /// </summary>
    private static decimal Pick(decimal? overridden, decimal packageValue, decimal cap, string what, List<string> notices,
        Func<decimal, string> show, string suffix = "", string whatFor = "")
    {
        if (overridden is { } o)
        {
            if (o < 0)
                throw new ArgumentOutOfRangeException(nameof(overridden), $"{what} cannot be negative.");
            if (o > cap + CapTolerance)
                throw new ArgumentOutOfRangeException(nameof(overridden),
                    $"{what} of {show(o)} is above the statutory maximum of {show(cap)}{suffix}{whatFor}. Overrides go up to the cap, not past it.");
            return o;
        }

        if (packageValue <= cap) return packageValue;

        notices.Add($"{what} reduced from {show(packageValue)} to the statutory maximum of {show(cap)}{suffix}{whatFor}.");
        return cap;
    }

    private static string Money(decimal value) =>
        "R " + value.ToString("N2", System.Globalization.CultureInfo.InvariantCulture);

    private static decimal Round(decimal value) => DayCount.Round(value);
}
