using System.Security.Cryptography;
using System.Text;
using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using static AMPay.Domain.Contracts.ContractFormat;

namespace AMPay.Infrastructure.Contracts;

/// <summary>
/// Settlement statements (NCA s113, s125): worked out from the ledger, locked, emailed with the
/// PDF and one link where the client reads it, accepts it online and pays by Pay Now. Free of
/// charge, for any date the client chooses, never blocked.
/// </summary>
public class SettlementService
{
    public const int MaxFailedAttempts = 5;
    /// <summary>How far ahead a settlement date may be chosen.</summary>
    public const int MaxDaysAhead = 60;

    private readonly AppDbContext _db;
    private readonly IMessageSender _messages;
    private readonly ContractService _contracts;
    private readonly ILogger<SettlementService> _log;

    public SettlementService(AppDbContext db, IMessageSender messages, ContractService contracts, ILogger<SettlementService> log)
    {
        _db = db;
        _messages = messages;
        _contracts = contracts;
        _log = log;
    }

    public record IssueOutcome(SettlementQuote Quote, string Link, bool Emailed, string? Problem);

    /// <summary>
    /// Works out and locks a settlement statement for the date given (today when none), replaces
    /// any earlier open one, and emails it with the PDF and the client's link.
    /// </summary>
    public async Task<IssueOutcome> IssueAsync(Guid loanId, DateTime? settlementDate, SettlementRequestedVia via,
        string? userId, string publicBaseUrl, CancellationToken ct = default)
    {
        var loan = await _db.Loans
            .Include(l => l.Schedule)
            .Include(l => l.Collections)
            .FirstOrDefaultAsync(l => l.Id == loanId, ct)
            ?? throw new ContractException("The loan was not found.");

        if (loan.Status != LoanStatus.Disbursed)
            throw new ContractException("A settlement statement is for a loan that has been paid out and is being collected.");

        var today = Sast.DateOf(DateTime.UtcNow);
        var date = (settlementDate ?? today).Date;
        if (date < today) throw new ContractException("The settlement date cannot be in the past.");
        if (date > today.AddDays(MaxDaysAhead)) throw new ContractException($"Choose a settlement date within {MaxDaysAhead} days.");

        var calc = loan.PricingVersion >= 2
            ? await ByTheDayAsync(loan, date, ct)
            : SettlementCalculator.Calculate(loan, loan.Schedule, loan.Collections, date);
        if (calc.SettlementAmount <= 0m)
            throw new ContractException(calc.Overpaid > 0
                ? $"Nothing is owed: the client has paid R {calc.Overpaid:N2} more than settles the loan."
                : "Nothing is owed on this loan.");

        var now = DateTime.UtcNow;
        var previous = await _db.SettlementQuotes.Where(q => q.LoanId == loanId).ToListAsync(ct);
        foreach (var open in previous.Where(q => q.Status == SettlementQuoteStatus.Issued))
        {
            open.Status = SettlementQuoteStatus.Cancelled;
            open.CancelledUtc = now;
            open.CancelledReason = "Replaced by a newer settlement statement.";
            open.AccessTokenHash = null;
        }

        var issue = previous.Count == 0 ? 1 : previous.Max(q => q.Issue) + 1;
        var client = await _db.Clients.Include(c => c.Addresses).AsNoTracking().FirstAsync(c => c.Id == loan.ClientId, ct);
        var email = client.Addresses.Select(a => a.EmailAddress).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
        var mobile = client.Addresses.Select(a => a.MobileNumber).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));

        var quote = new SettlementQuote
        {
            TenantId = loan.TenantId,
            LoanId = loan.Id,
            ClientId = loan.ClientId,
            Issue = issue,
            Reference = $"{loan.LoanNumber}/S{issue}",
            RequestedVia = via,
            RequestedByUserId = userId,
            RequestedUtc = now,
            IssuedUtc = now,
            SettlementDate = date,
            ExpiresOn = SettlementCalculator.ExpiresOn(today, date),
            AmountLent = calc.AmountLent,
            FeesLevied = calc.FeesLevied,
            InterestAccrued = calc.InterestAccrued,
            InsuranceLevied = calc.InsuranceLevied,
            PaymentsReceived = calc.PaymentsReceived,
            OutstandingBalance = calc.OutstandingBalance,
            ChargeableInterest = calc.ChargeableInterest,
            ChargeableFees = calc.ChargeableFees,
            SettlementAmount = calc.SettlementAmount,
            ArrearsAmount = calc.ArrearsAmount,
            AnnualInterestRate = Math.Round(loan.MonthlyInterestRate * 12m * 100m, 2),
            InstalmentsTotal = calc.InstalmentsTotal,
            InstalmentsRemaining = calc.InstalmentsRemaining
        };

        // The exact amount, payable by card or instant EFT, matched back to this statement.
        var payNow = new PayNowTransaction
        {
            TenantId = loan.TenantId,
            ClientId = loan.ClientId,
            PaymentReference = $"STL-{loan.LoanNumber}-{issue}",
            Amount = quote.SettlementAmount,
            Description = $"Settlement {quote.Reference}",
            CustomerName = client.FullName,
            CustomerEmail = email,
            CustomerMobile = mobile,
            Status = PaymentStatus.Created
        };
        _db.PayNowTransactions.Add(payNow);
        quote.PayNowTransactionId = payNow.Id;

        var token = NewToken();
        quote.AccessTokenHash = Hash(token);
        _db.SettlementQuotes.Add(quote);
        await _db.SaveChangesAsync(ct);

        var link = $"{publicBaseUrl.TrimEnd('/')}/s/{token}";
        var (emailed, problem) = await EmailAsync(quote, link, accepted: false, ct);
        if (emailed)
        {
            quote.DeliveredUtc = DateTime.UtcNow;
            quote.DeliveryChannel = "email";
            quote.Recipient = email;
            await _db.SaveChangesAsync(ct);
        }

        _log.LogInformation("Settlement statement {Reference} issued for {Amount} ({Via}).", quote.Reference, quote.SettlementAmount, via);
        return new IssueOutcome(quote, link, emailed, problem);
    }

    /// <summary>A fresh link for the same locked statement (the earlier link stops working), emailed again.</summary>
    public async Task<IssueOutcome> ResendAsync(Guid quoteId, string publicBaseUrl, CancellationToken ct = default)
    {
        var quote = await _db.SettlementQuotes.FirstOrDefaultAsync(q => q.Id == quoteId, ct)
                    ?? throw new ContractException("The settlement statement was not found.");
        if (!quote.IsOpenOn(Sast.DateOf(DateTime.UtcNow)))
            throw new ContractException("This statement is no longer open. Prepare a new one.");

        var token = NewToken();
        quote.AccessTokenHash = Hash(token);
        await _db.SaveChangesAsync(ct);
        var link = $"{publicBaseUrl.TrimEnd('/')}/s/{token}";
        var (emailed, problem) = await EmailAsync(quote, link, quote.AcceptedUtc is not null, ct);
        if (emailed && quote.DeliveredUtc is null) { quote.DeliveredUtc = DateTime.UtcNow; await _db.SaveChangesAsync(ct); }
        return new IssueOutcome(quote, link, emailed, problem);
    }

    public async Task CancelAsync(Guid quoteId, string reason, CancellationToken ct = default)
    {
        var quote = await _db.SettlementQuotes.FirstOrDefaultAsync(q => q.Id == quoteId, ct)
                    ?? throw new ContractException("The settlement statement was not found.");
        if (quote.Status != SettlementQuoteStatus.Issued) throw new ContractException("Only an open statement can be cancelled.");
        quote.Status = SettlementQuoteStatus.Cancelled;
        quote.CancelledUtc = DateTime.UtcNow;
        quote.CancelledReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled by staff." : reason.Trim();
        quote.AccessTokenHash = null;
        await _db.SaveChangesAsync(ct);
    }

    public Task<SettlementQuote?> FindByTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return Task.FromResult<SettlementQuote?>(null);
        var hash = Hash(token);
        return _db.SettlementQuotes.FirstOrDefaultAsync(q => q.AccessTokenHash == hash, ct);
    }

    /// <summary>The client accepts the statement: ID number, full name and a tick. Five wrong IDs close the link.</summary>
    public async Task AcceptOnlineAsync(SettlementQuote quote, string? fullName, string? idNumber, bool accepted,
        string? ip, string? userAgent, CancellationToken ct = default)
    {
        if (!quote.IsOpenOn(Sast.DateOf(DateTime.UtcNow)))
            throw new ContractException("This settlement statement is no longer open. Ask for a new one.");
        if (quote.AcceptedUtc is not null) return;
        if (quote.FailedAttempts >= MaxFailedAttempts)
            throw new ContractException("Too many wrong ID numbers. Contact us for a new link.");
        if (!accepted) throw new ContractException("Tick the box to confirm you accept the settlement statement.");
        if (string.IsNullOrWhiteSpace(fullName)) throw new ContractException("Type your full name.");

        var client = await _db.Clients.AsNoTracking().FirstAsync(c => c.Id == quote.ClientId, ct);
        if (Digits(idNumber) is not { Length: > 0 } typed || typed != Digits(client.IdNumber))
        {
            quote.FailedAttempts++;
            await _db.SaveChangesAsync(ct);
            throw new ContractException(quote.FailedAttempts >= MaxFailedAttempts
                ? "Too many wrong ID numbers. The link is closed - contact us for a new one."
                : "That ID number does not match our records.");
        }

        quote.AcceptedUtc = DateTime.UtcNow;
        quote.AcceptedName = fullName.Trim().Length > 200 ? fullName.Trim()[..200] : fullName.Trim();
        quote.AcceptedIp = ip?.Length > 64 ? ip[..64] : ip;
        quote.AcceptedUserAgent = userAgent?.Length > 400 ? userAgent[..400] : userAgent;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Settlement statement {Reference} accepted online.", quote.Reference);

        try { await EmailAsync(quote, null, accepted: true, ct); }
        catch (Exception ex) { _log.LogWarning("Accepted settlement copy not emailed: {Message}", ex.Message); }
    }

    public async Task<string?> PayLinkAsync(SettlementQuote quote, string publicBaseUrl, CancellationToken ct = default)
    {
        if (quote.PayNowTransactionId is not { } id) return null;
        var reference = await _db.PayNowTransactions.AsNoTracking().Where(p => p.Id == id)
            .Select(p => p.PaymentReference).FirstOrDefaultAsync(ct);
        return reference is null ? null : $"{publicBaseUrl.TrimEnd('/')}/Checkout/Pay?reference={Uri.EscapeDataString(reference)}";
    }

    public async Task<byte[]> RenderPdfAsync(SettlementQuote quote, string? payLink, CancellationToken ct = default)
    {
        var loan = await _db.Loans.AsNoTracking().Include(l => l.Schedule).FirstAsync(l => l.Id == quote.LoanId, ct);
        var client = await _db.Clients.AsNoTracking().FirstAsync(c => c.Id == quote.ClientId, ct);
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == quote.TenantId, ct);
        var dates = loan.Schedule.Select(e => e.DueDate.Date).OrderBy(d => d).ToList();
        return SettlementStatementRenderer.Render(new SettlementStatementView(
            quote, loan.LoanNumber, client.ClientNumber, client.FullName, client.IdNumber,
            tenant.Name, tenant.TradingName, tenant.PhysicalAddress, tenant.PostalAddress,
            tenant.ContactNumber, tenant.ContactEmail, tenant.NcrNumber,
            dates.Count > 0 ? dates[0] : null, dates.Count > 0 ? dates[^1] : null,
            loan.Frequency.ToString(), payLink, _contracts.LogoOf(quote.TenantId)?.Data));
    }

    public static string FileNameFor(SettlementQuote q) =>
        new string(q.Reference.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '-').ToArray())
        + (q.AcceptedUtc is not null ? "-accepted" : "") + ".pdf";

    private async Task<(bool Sent, string? Problem)> EmailAsync(SettlementQuote quote, string? link, bool accepted, CancellationToken ct)
    {
        var client = await _db.Clients.Include(c => c.Addresses).AsNoTracking().FirstAsync(c => c.Id == quote.ClientId, ct);
        var to = client.Addresses.Select(a => a.EmailAddress).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
        if (to is null) return (false, "There is no email address for this client. Hand them the link another way.");

        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == quote.TenantId, ct);
        var lender = tenant.TradingName ?? tenant.Name;
        var baseUrl = link is null ? null : link[..link.IndexOf("/s/", StringComparison.Ordinal)];
        var payLink = baseUrl is null ? null : await PayLinkAsync(quote, baseUrl, ct);
        var pdf = await RenderPdfAsync(quote, payLink, ct);

        var body = accepted
            ? $"Dear {client.FullName},\n\nThank you - you accepted settlement statement {quote.Reference}. Your copy is attached.\n\n" +
              $"Pay {Money(quote.SettlementAmount)} by {Date(quote.ExpiresOn)} to close your loan.\n\n" +
              $"If you have questions, contact us on {tenant.ContactNumber}.\n\n{lender}"
            : $"Dear {client.FullName},\n\nYour settlement statement {quote.Reference} is attached (PDF).\n\n" +
              $"To close your loan, pay {Money(quote.SettlementAmount)} by {Date(quote.ExpiresOn)}. " +
              $"This amount is fixed until then.\n\n" +
              $"Open this link to read it, accept it online and pay by card or instant EFT - no password or PIN is needed:\n{link}\n\n" +
              "To accept you will type your full name and ID number. Keep this email private: the link is yours alone.\n\n" +
              $"If you did not ask to settle your loan with {lender}, contact us on {tenant.ContactNumber}.\n\n{lender}";

        var result = await _messages.SendAsync(new OutgoingMessage(
            MessageChannel.Email, to, body,
            Subject: accepted ? $"Your accepted settlement statement {quote.Reference}" : $"Your settlement statement - {quote.Reference}",
            TenantId: quote.TenantId, Context: $"Settlement {quote.Reference}",
            AuditBody: $"Settlement statement {quote.Reference} {(accepted ? "accepted copy" : "and link")} sent (link withheld from the audit copy).",
            Attachments: new[] { new MessageAttachment(FileNameFor(quote), "application/pdf", pdf) }), ct);

        return result.Status switch
        {
            MessageStatus.Failed => (false, $"The email could not be delivered ({result.Error})."),
            MessageStatus.Stubbed => (false, "No email provider is connected, so the statement was recorded but not delivered."),
            _ => (true, null)
        };
    }

    private static string Digits(string? s) => new((s ?? "").Where(char.IsDigit).ToArray());

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>
    /// A version 2 loan's settlement, by the day (charge notes, section 6): unpaid principal, plus
    /// unpaid interest, fees and CPI up to the settlement date, nothing after it, no penalty.
    /// </summary>
    private async Task<SettlementCalculator.Result> ByTheDayAsync(Loan loan, DateTime date, CancellationToken ct)
    {
        var charges = await _db.LoanCharges.AsNoTracking().Where(c => c.LoanId == loan.Id).ToListAsync(ct);
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == loan.TenantId, ct);
        var homeLoan = await _db.CreditPackages.AsNoTracking()
            .AnyAsync(p => p.Id == loan.CreditPackageId && p.Tier == CreditTier.Home, ct);
        var f = EarlySettlement.For(Credit.LoanAccounts.TermsFor(loan), Credit.LoanAccounts.PaymentsFor(loan),
            Credit.LoanAccounts.ChargesFor(charges), date, Credit.LoanAccounts.RulesFor(tenant), homeLoan);
        var a = f.Account;
        var fees = a.InitiationFee + a.ServiceFees + a.Vat + a.Letters + a.CollectionCosts - f.InitiationFeeRefund;
        var outstanding = a.Outstanding - f.InitiationFeeRefund;
        var rows = loan.Schedule.ToList();
        return new SettlementCalculator.Result(
            AmountLent: loan.Principal + loan.FuneralCover + loan.ThirdPartyPayment,
            FeesLevied: fees,
            InterestAccrued: a.Interest,
            InsuranceLevied: a.Cpi,
            PaymentsReceived: a.Paid,
            OutstandingBalance: Math.Max(0m, outstanding),
            ChargeableInterest: 0m,
            ChargeableFees: f.TerminationCharge,
            SettlementAmount: f.Amount,
            ArrearsAmount: a.Overdue,
            InstalmentsTotal: rows.Count,
            InstalmentsRemaining: rows.Count(e => e.PaidAmount < e.InstalmentTotal),
            Overpaid: Math.Max(0m, -(outstanding + f.TerminationCharge)));
    }
}
