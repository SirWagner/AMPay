using AMPay.Domain.Enums;

namespace AMPay.Domain.Credit;

/// <summary>
/// What a loan owes on any day, worked out from its terms, the payments received and the charges
/// a person added - the same rules as the quote (charge notes, sections 4, 6 and 7):
/// <list type="bullet">
/// <item>Interest by the day on the unpaid principal at the rate saved on the loan, never a higher default rate.</item>
/// <item>The service fee per calendar month while the loan is open: pro rata in the payout month,
/// in full after, and after the final due date only when the lender's setting allows it.</item>
/// <item>CPI for each instalment period (and, if cover continues, each month after the final due date).</item>
/// <item>Each payment on the day received: interest, then fees and charges, then principal.</item>
/// <item>From the first missed due date, everything added may not come to more than the principal
/// unpaid on that day (s103(5)); charges stop when they reach it.</item>
/// </list>
/// </summary>
public static class LoanAccount
{
    public record Terms(
        DateTime PayoutDate,
        InterestMethod Method,
        decimal MonthlyRate,
        decimal ServiceFee,          // before VAT
        decimal VatRate,
        decimal CpiRate,
        decimal InitiationFee,       // before VAT
        decimal Principal,           // the total loan amount (d)
        IReadOnlyList<(DateTime Due, decimal Amount)> Instalments,
        bool InterestOnInitiationFee = false);

    public record Payment(DateTime Date, decimal Amount);

    public record Charge(DateTime Date, LoanChargeKind Kind, decimal Amount);

    public record State
    {
        public DateTime AsOf { get; init; }
        public decimal UnpaidPrincipal { get; init; }
        public decimal UnpaidInterest { get; init; }
        /// <summary>Initiation and service fees with their VAT, CPI, letters and collection costs not yet paid.</summary>
        public decimal UnpaidFees { get; init; }
        public decimal Outstanding => UnpaidPrincipal + UnpaidInterest + UnpaidFees;
        /// <summary>The CPI part of <see cref="UnpaidFees"/>. Fees are paid before CPI.</summary>
        public decimal UnpaidCpi { get; init; }

        /// <summary>What should have been paid by now and was not, with charges outside the schedule.</summary>
        public decimal Overdue { get; init; }

        // What was charged since payout.
        public decimal Interest { get; init; }
        public decimal InitiationFee { get; init; }
        public decimal ServiceFees { get; init; }
        public decimal Vat { get; init; }
        public decimal Cpi { get; init; }
        public decimal Letters { get; init; }
        public decimal CollectionCosts { get; init; }
        public decimal Paid { get; init; }
        public decimal PaidToInterest { get; init; }
        public decimal PaidToFees { get; init; }
        public decimal PaidToPrincipal { get; init; }

        /// <summary>The missed due date the current default runs from, or null.</summary>
        public DateTime? DefaultFrom { get; init; }
        /// <summary>The principal unpaid on that day: the most that may be added during the default.</summary>
        public decimal? Cap { get; init; }
        public decimal LateCharges { get; init; }
        public DateTime? CapReachedOn { get; init; }
    }

    /// <summary>
    /// The account at the start of <paramref name="asOf"/>: interest up to, not including, that day.
    /// That is also the settlement amount for that date (no early settlement penalty).
    /// </summary>
    public static State At(Terms t, IEnumerable<Payment> payments, IEnumerable<Charge> charges, DateTime asOf, LendingRules? rules = null)
    {
        rules ??= LendingRules.Defaults;
        var end = asOf.Date;
        var start = t.PayoutDate.Date;
        var dues = t.Instalments.OrderBy(i => i.Due).ToList();
        var finalDue = dues.Count > 0 ? dues[^1].Due.Date : start;
        var pays = payments.Where(p => p.Amount > 0).GroupBy(p => p.Date.Date).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
        var manual = charges.Where(c => c.Amount > 0).GroupBy(c => c.Date.Date).ToDictionary(g => g.Key, g => g.ToList());

        var principalLog = new Dictionary<DateTime, decimal>();
        var addedLog = new Dictionary<DateTime, decimal>();
        var initVat = Round(t.InitiationFee * t.VatRate);
        decimal principal = t.InterestOnInitiationFee ? t.Principal + t.InitiationFee + initVat : t.Principal;
        decimal interestOwed = 0m, feesOwed = t.InterestOnInitiationFee ? 0m : t.InitiationFee + initVat;
        decimal cpiOwed = 0m;
        decimal accrued = 0m;                        // unrounded interest not yet posted
        decimal sumInterest = 0m, sumSvc = 0m, sumVat = initVat, sumCpi = 0m, sumLetters = 0m, sumCosts = 0m;
        decimal paid = 0m, toInterest = 0m, toFees = 0m, toPrincipal = 0m;
        decimal outsideSchedule = 0m;                // charges after the final due date, and manual ones

        DateTime? defaultFrom = null;
        decimal? cap = null;
        decimal late = 0m;                           // everything added since defaultFrom, unrounded interest included
        DateTime? capReachedOn = null;
        var capReached = false;

        principalLog[start] = principal;

        bool Open() => principal + interestOwed + feesOwed + cpiOwed + accrued > 0.004m;

        // Adds a charge, held to the cap while in default. Returns what was added.
        decimal Add(decimal amount, bool countsOutsideSchedule, DateTime day)
        {
            if (amount <= 0m) return 0m;
            if (defaultFrom is not null && cap is { } c)
            {
                if (capReached) return 0m;
                if (late + amount >= c)
                {
                    amount = Math.Max(0m, c - late);
                    capReached = true;
                    capReachedOn ??= day;
                }
                late += amount;
            }
            if (countsOutsideSchedule) outsideSchedule += amount;
            return amount;
        }

        var lastCpiStart = DateTime.MinValue;
        var day = start;
        while (day < end)
        {
            var afterFinal = day > finalDue;

            // A missed due date starts a default the day after; charges from the due date itself count.
            if (defaultFrom is null)
            {
                var cum = 0m;
                foreach (var d in dues.Where(d => d.Due.Date < day))
                {
                    cum += d.Amount;
                    if (cum - paid > 0.005m && Open()) { defaultFrom = d.Due.Date; break; }
                }
                if (defaultFrom is not null)
                {
                    cap = UnpaidPrincipalOn(defaultFrom.Value);
                    late = LateSince(defaultFrom.Value);
                    if (late >= cap) { late = cap.Value; capReached = true; capReachedOn = day; }
                }
            }

            // ---- charges that fall on this day ----
            if (Open())
            {
                if (day == start)
                {
                    var fee = Round(DayCount.FirstMonthServiceFee(t.ServiceFee, start));
                    PostServiceFee(fee, day, false);
                }
                else if (day.Day == 1 && (!afterFinal || rules.ServiceFeeAfterFinalDue))
                {
                    PostServiceFee(t.ServiceFee, day, afterFinal);
                }

                var cpiStart = day == start || dues.Any(d => d.Due.Date == day && d.Due.Date < finalDue)
                               || (afterFinal || day == finalDue) && rules.CpiAfterFinalDue && IsMonthlyAnniversary(finalDue, day);
                if (cpiStart && day != lastCpiStart)
                {
                    var cpi = Add(Round(principal * t.CpiRate), day >= finalDue, day);
                    cpiOwed += cpi; sumCpi += cpi; lastCpiStart = day;
                    Log(day, cpi);
                }
            }

            if (manual.TryGetValue(day, out var todays))
                foreach (var c in todays)
                {
                    var added = Add(c.Amount, true, day);
                    feesOwed += added;
                    if (c.Kind == LoanChargeKind.DefaultLetter) sumLetters += added; else sumCosts += added;
                    Log(day, added);
                }

            // ---- interest posts at each due date and with each payment ----
            if (dues.Any(d => d.Due.Date == day)) PostInterest();

            if (pays.TryGetValue(day, out var amount))
            {
                PostInterest();
                paid += amount;
                var x = Math.Min(amount, interestOwed); interestOwed -= x; toInterest += x; amount -= x;
                x = Math.Min(amount, feesOwed); feesOwed -= x; toFees += x; amount -= x;
                x = Math.Min(amount, cpiOwed); cpiOwed -= x; toFees += x; amount -= x;
                x = Math.Min(amount, principal); principal -= x; toPrincipal += x; amount -= x;
                principalLog[day] = principal;

                // Back up to date ends the default; a later miss starts a new one with a new cap.
                if (defaultFrom is not null && dues.Where(d => d.Due.Date <= day).Sum(d => d.Amount) - paid <= 0.005m)
                {
                    defaultFrom = null; cap = null; late = 0m; capReached = false;
                }
            }

            // ---- one day's interest ----
            if (principal > 0m && !capReached)
            {
                var i = DayCount.OneDay(principal, t.MonthlyRate, t.Method, day);
                if (defaultFrom is not null && cap is { } c)
                {
                    if (late + i >= c) { i = c - late; capReached = true; capReachedOn ??= day.AddDays(1); }
                    late += i;
                }
                if (day >= finalDue) outsideSchedule += i;
                accrued += i;
                Log(day, i);
            }

            principalLog[day.AddDays(1)] = principal;
            day = day.AddDays(1);
        }

        PostInterest();

        var scheduledDue = dues.Where(d => d.Due.Date < end).Sum(d => d.Amount);
        var outstanding = principal + interestOwed + feesOwed + cpiOwed;
        var overdue = Math.Min(outstanding, Math.Max(0m, scheduledDue - paid) + Round(outsideSchedule));

        return new State
        {
            AsOf = end,
            UnpaidPrincipal = Round(principal),
            UnpaidInterest = Round(interestOwed),
            UnpaidFees = Round(feesOwed + cpiOwed),
            UnpaidCpi = Round(cpiOwed),
            Overdue = Round(Math.Max(0m, overdue)),
            Interest = Round(sumInterest),
            InitiationFee = t.InitiationFee,
            ServiceFees = Round(sumSvc),
            Vat = Round(sumVat),
            Cpi = Round(sumCpi),
            Letters = Round(sumLetters),
            CollectionCosts = Round(sumCosts),
            Paid = paid,
            PaidToInterest = toInterest,
            PaidToFees = toFees,
            PaidToPrincipal = toPrincipal,
            DefaultFrom = defaultFrom,
            Cap = cap,
            LateCharges = Round(late),
            CapReachedOn = capReachedOn
        };

        // ---------------------------------------------------------------- helpers

        void PostInterest()
        {
            var posted = Round(accrued);
            interestOwed += posted;
            sumInterest += posted;
            accrued = 0m;
        }

        void PostServiceFee(decimal fee, DateTime d, bool outside)
        {
            var vat = Round(fee * t.VatRate);
            var added = Add(fee + vat, outside, d);
            if (added < fee + vat)
            {
                // Held to the cap: keep the fee and VAT in proportion.
                var ex = fee + vat == 0m ? 0m : Round(added * fee / (fee + vat));
                sumSvc += ex; sumVat += added - ex;
            }
            else { sumSvc += fee; sumVat += vat; }
            feesOwed += added;
            Log(d, added);
        }

        decimal UnpaidPrincipalOn(DateTime d) =>
            principalLog.Where(kv => kv.Key <= d).OrderBy(kv => kv.Key).Select(kv => kv.Value).DefaultIfEmpty(principal).Last();

        decimal LateSince(DateTime d) => addedLog.Where(kv => kv.Key >= d).Sum(kv => kv.Value);

        void Log(DateTime d, decimal amount)
        {
            if (amount == 0m) return;
            addedLog[d] = addedLog.TryGetValue(d, out var v) ? v + amount : amount;
        }
    }

    private static bool IsMonthlyAnniversary(DateTime finalDue, DateTime day)
    {
        if (day <= finalDue) return day == finalDue;
        for (var k = 1; k < 600; k++)
        {
            var a = DayCount.DueDate(finalDue, k);
            if (a == day) return true;
            if (a > day) return false;
        }
        return false;
    }

    private static decimal Round(decimal v) => DayCount.Round(v);
}

/// <summary>
/// The early settlement figure (charge notes, section 6): unpaid principal, plus unpaid interest,
/// fees and CPI up to the settlement date, nothing after it and no penalty - with the two lender
/// settings: a pro-rated initiation fee when the full fee is not kept, and the early termination
/// charge the Act allows on home loans and loans of R250 000 or more.
/// </summary>
public static class EarlySettlement
{
    public record Figure(LoanAccount.State Account, decimal InitiationFeeRefund, decimal TerminationCharge)
    {
        public decimal Amount => Math.Max(0m, Account.Outstanding - InitiationFeeRefund + TerminationCharge);
    }

    public const decimal LargeAgreement = 250_000m;

    public static Figure For(LoanAccount.Terms t, IEnumerable<LoanAccount.Payment> payments, IEnumerable<LoanAccount.Charge> charges,
        DateTime settlementDate, LendingRules? rules = null, bool homeLoan = false, int noticeMonthsGiven = 0)
    {
        rules ??= LendingRules.Defaults;
        var account = LoanAccount.At(t, payments, charges, settlementDate, rules);

        var refund = 0m;
        if (!rules.KeepInitiationFeeOnSettlement && t.Instalments.Count > 0)
        {
            var total = (t.Instalments.Max(i => i.Due).Date - t.PayoutDate.Date).Days;
            var used = Math.Clamp((settlementDate.Date - t.PayoutDate.Date).Days, 0, total);
            var fee = t.InitiationFee + DayCount.Round(t.InitiationFee * t.VatRate);
            refund = total <= 0 ? 0m : DayCount.Round(fee * (total - used) / total);
            refund = Math.Min(refund, Math.Max(0m, account.InitiationFee + DayCount.Round(t.InitiationFee * t.VatRate) - 0m));
        }

        var termination = 0m;
        if (rules.EarlyTerminationCharge && (homeLoan || t.Principal >= LargeAgreement))
        {
            var months = Math.Max(0, 3 - noticeMonthsGiven);
            termination = DayCount.Round(account.UnpaidPrincipal * t.MonthlyRate * months);
        }

        return new Figure(account, refund, termination);
    }
}
