using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Infrastructure.Data;
using AMPay.Web.Controllers;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Services;

/// <summary>
/// A debit mandate, DebiCheck or eMandate, may only be raised for a loan whose current quote the
/// client has accepted and whose current agreement they have signed. One rule for every screen.
/// </summary>
public record MandateGate(Guid LoanId, string LoanNumber, bool QuoteAccepted, bool AgreementSigned)
{
    public bool Ready => QuoteAccepted && AgreementSigned;

    public string? Problem => Ready ? null
        : $"The debit mandate for {LoanNumber} is waiting for the client: " +
          string.Join(" and ", new[]
          {
              QuoteAccepted ? null : "the quote must be accepted",
              AgreementSigned ? null : "the agreement must be signed"
          }.Where(s => s is not null)) + " first.";

    /// <summary>The latest quote that still stands decides: an older acceptance does not cover new terms.</summary>
    public static bool IsAccepted(IEnumerable<CreditQuote> quotes) =>
        quotes.Where(q => q.Status is not (QuoteStatus.Voided or QuoteStatus.Expired))
            .MaxBy(q => q.Issue)?.Status == QuoteStatus.Accepted;

    public static bool IsSigned(IEnumerable<LoanContract> contracts) =>
        contracts.Where(c => c.Status != ContractStatus.Voided)
            .MaxBy(c => c.Issue)?.Status == ContractStatus.Signed;

    public static async Task<MandateGate> ForAsync(AppDbContext db, Loan loan, CancellationToken ct = default) =>
        new(loan.Id, loan.LoanNumber,
            IsAccepted(await db.CreditQuotes.AsNoTracking().Where(q => q.LoanId == loan.Id).ToListAsync(ct)),
            IsSigned(await db.LoanContracts.AsNoTracking().Where(c => c.LoanId == loan.Id).ToListAsync(ct)));

    /// <summary>The client's approved or paid-out loans that have no working mandate yet, newest first.</summary>
    public static async Task<List<MandateGate>> WaitingAsync(AppDbContext db, Guid clientId, CancellationToken ct = default)
    {
        var loans = await db.Loans.AsNoTracking().Include(l => l.Mandate)
            .Where(l => l.ClientId == clientId && (l.Status == LoanStatus.Approved || l.Status == LoanStatus.Disbursed))
            .OrderByDescending(l => l.CreatedUtc).ToListAsync(ct);

        var gates = new List<MandateGate>();
        foreach (var l in loans.Where(l => l.Mandate is null || MandatesController.IsDeadMandate(l.Mandate.Status)))
            gates.Add(await ForAsync(db, l, ct));
        return gates;
    }

    /// <summary>A DebiCheck mandate the client's bank has approved: the only thing that lets a loan pay out normally.</summary>
    public static bool IsApprovedDebiCheck(DebiCheckMandate? m) =>
        m is { Status: MandateStatus.Authenticated } && m.MandateType != MandateType.NetcashEMandate;

    /// <summary>
    /// Why the loan cannot be paid out yet without a manager's exception, or null when it can.
    /// The money only moves once the client's bank has approved the DebiCheck: after pay-out
    /// nothing makes the client approve it.
    /// </summary>
    public static string? PayOutProblem(DebiCheckMandate? current, DebiCheckMandate? pendingDebiCheck)
    {
        if (IsApprovedDebiCheck(current)) return null;
        if (pendingDebiCheck is not null)
            return "The DebiCheck is waiting at the client's bank. Pay out once the client has approved it in their banking app.";
        if (current is { MandateType: MandateType.NetcashEMandate, Status: MandateStatus.Authenticated })
            return "The eMandate is signed, but no DebiCheck has been approved yet. Request DebiCheck and pay out once the client's bank approves it.";
        if (IsUnsignedEMandate(current))
            return "The client has not signed the eMandate yet, and no DebiCheck has been approved.";
        return "No approved DebiCheck on this loan. Send the eMandate, then request DebiCheck; pay out once the client's bank approves it.";
    }

    public const int MinExceptionReasonLength = 10;
    public const int MaxExceptionReasonLength = 500;

    /// <summary>Why a manager's pay-out exception is refused, or null when it is complete.</summary>
    public static string? ExceptionProblem(string? reason, bool acknowledged)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < MinExceptionReasonLength)
            return $"Paying out without an approved DebiCheck needs a reason of at least {MinExceptionReasonLength} characters.";
        if (reason.Trim().Length > MaxExceptionReasonLength)
            return $"Keep the reason under {MaxExceptionReasonLength} characters.";
        if (!acknowledged)
            return "Tick the box to confirm you accept the risk of paying out without an approved DebiCheck.";
        return null;
    }

    /// <summary>An eMandate the client has not answered: it may be sent again.</summary>
    public static bool IsUnsignedEMandate(DebiCheckMandate? m) =>
        m is { MandateType: MandateType.NetcashEMandate, Status: MandateStatus.AwaitingDebtorAuthentication };

    /// <summary>
    /// Why DebiCheck cannot be requested for this loan now, or null when it can. The client signs
    /// the eMandate first: that puts the account on Netcash's debit order masterfile, which DebiCheck
    /// needs, and it keeps collecting until the bank approves the DebiCheck.
    /// </summary>
    public static async Task<string?> DebiCheckProblemAsync(AppDbContext db, Loan loan, CancellationToken ct = default)
    {
        if (loan.Status is not (LoanStatus.Approved or LoanStatus.Disbursed))
            return "DebiCheck can only be requested for an approved loan.";
        var gate = await ForAsync(db, loan, ct);
        if (!gate.Ready) return gate.Problem;

        var current = loan.MandateId is null ? null : await db.Mandates.AsNoTracking().FirstOrDefaultAsync(m => m.Id == loan.MandateId, ct);
        if (current is { MandateType: not MandateType.NetcashEMandate, Status: MandateStatus.Authenticated })
            return "This loan is already collected by an approved DebiCheck mandate.";
        if (current is not { MandateType: MandateType.NetcashEMandate, Status: MandateStatus.Authenticated })
            return "The client must sign the eMandate first. Send it from the loan; DebiCheck can be requested once it is signed.";

        if (await PendingDebiCheckAsync(db, loan.TenantId, current.AccountReference, ct) is not null)
            return "A DebiCheck request for this loan is already with the client's bank.";
        return null;
    }

    /// <summary>A DebiCheck request still waiting at the bank for this eMandate's account reference.</summary>
    public static Task<DebiCheckMandate?> PendingDebiCheckAsync(AppDbContext db, Guid tenantId, string accountReference, CancellationToken ct = default) =>
        db.Mandates.AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.MandateType != MandateType.NetcashEMandate && m.AccountReference == accountReference &&
                        (m.Status == MandateStatus.Draft || m.Status == MandateStatus.SubmittedToBank || m.Status == MandateStatus.AwaitingDebtorAuthentication || m.Status == MandateStatus.PendingMasterfile))
            .OrderByDescending(m => m.CreatedUtc).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Once the bank approves a DebiCheck, the loan collects by it instead of the eMandate it was
    /// requested on (same account reference). Returns the loan, or null when none was waiting for it.
    /// </summary>
    public static async Task<Loan?> LinkDebiCheckAsync(AppDbContext db, DebiCheckMandate debiCheck, CancellationToken ct = default)
    {
        if (debiCheck.MandateType == MandateType.NetcashEMandate || debiCheck.Status != MandateStatus.Authenticated) return null;
        var loan = await db.Loans.Include(l => l.Mandate).FirstOrDefaultAsync(l =>
            l.TenantId == debiCheck.TenantId && l.Mandate != null && l.Mandate.MandateType == MandateType.NetcashEMandate &&
            l.Mandate.AccountReference == debiCheck.AccountReference, ct);
        if (loan is not null) loan.MandateId = debiCheck.Id;
        return loan;
    }

    /// <summary>Why a mandate cannot be raised for this loan now, or null when it can.</summary>
    public static async Task<string?> ProblemForAsync(AppDbContext db, Loan loan, CancellationToken ct = default, bool resendEMandate = false)
    {
        if (loan.Status is not (LoanStatus.Approved or LoanStatus.Disbursed))
            return "A debit mandate can only be originated for an approved loan.";

        // A mandate that failed, was rejected or expired collects nothing, so it does not block another try.
        if (loan.MandateId is not null)
        {
            var existing = await db.Mandates.AsNoTracking().FirstOrDefaultAsync(m => m.Id == loan.MandateId, ct);
            if (existing is not null && !MandatesController.IsDeadMandate(existing.Status) &&
                !(resendEMandate && IsUnsignedEMandate(existing)))
                return "This loan already has a debit mandate.";
        }

        return (await ForAsync(db, loan, ct)).Problem;
    }
}
