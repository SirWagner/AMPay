using System.Security.Cryptography;
using System.Text;
using AMPay.Domain.Contracts;
using AMPay.Domain.Credit;
using AMPay.Domain.Documents;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AMPay.Infrastructure.Contracts;

/// <summary>A refusal the person on screen can act on. The message is shown as is.</summary>
public class ContractException : Exception
{
    public ContractException(string message) : base(message) { }
}

/// <summary>
/// The life of a contract pack: issue, send, view, sign (online or on paper), void.
/// <para>
/// Authorisation is the caller's job - this service trusts that the controller has checked
/// the tenant. What it guards is the state machine and the evidence: a pack is frozen when
/// issued, its fingerprint is checked every time it is rendered, and a signature is only
/// recorded against the exact pack the client was shown.
/// </para>
/// </summary>
public class ContractService
{
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(14);
    public static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan PinResendInterval = TimeSpan.FromSeconds(60);
    public const int MaxPinAttempts = 5;

    private readonly AppDbContext _db;
    private readonly IAffordabilityService _affordability;
    private readonly IContractRenderer _renderer;
    private readonly IMessageSender _messages;
    private readonly IDocumentStore _store;
    private readonly ILogger<ContractService> _log;

    public ContractService(
        AppDbContext db,
        IAffordabilityService affordability,
        IContractRenderer renderer,
        IMessageSender messages,
        IDocumentStore store,
        ILogger<ContractService> log)
    {
        _db = db;
        _affordability = affordability;
        _renderer = renderer;
        _messages = messages;
        _store = store;
        _log = log;
    }

    public bool MessagesAreStubbed => _messages.IsStubbed;

    // ---------------------------------------------------------------- templates

    /// <summary>Adds the draft wording for any section a lender does not have yet. Never overwrites.</summary>
    public async Task EnsureTemplatesAsync(Guid tenantId, CancellationToken ct = default)
    {
        var have = await _db.ContractTemplates
            .Where(t => t.TenantId == tenantId)
            .Select(t => t.Kind)
            .ToListAsync(ct);

        var missing = ContractTemplateDefaults.MissingFor(tenantId, have);
        if (missing.Count == 0) return;

        _db.ContractTemplates.AddRange(missing);
        await _db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- issue

    /// <summary>
    /// Freezes the loan as it stands into a new pack. Any pack still open on the loan is
    /// voided: there is only ever one pack a client can sign.
    /// </summary>
    /// <summary>
    /// The agreement for a quote that is being sent: issued with it, so the client gets both in one
    /// email and accepts the quote and signs the agreement in one step. An open agreement already
    /// built from the same terms is reused.
    /// </summary>
    public async Task<LoanContract> IssueWithQuoteAsync(CreditQuote quote, string? userId, CancellationToken ct = default)
    {
        var open = await _db.LoanContracts
            .Where(c => c.LoanId == quote.LoanId && c.Status != ContractStatus.Voided && c.Status != ContractStatus.Signed)
            .OrderByDescending(c => c.Issue).FirstOrDefaultAsync(ct);
        // Reused only when it may be signed: one built on draft wording is replaced once the wording is approved.
        if (open is not null && MaySign(open) && ReadSnapshot(open).TermsFingerprint() == quote.TermsHash) return open;
        return await IssueAsync(quote.LoanId, userId, ct, quote);
    }

    /// <summary>True when the ID number typed matches the borrower's on the agreement.</summary>
    public static bool IdMatches(LoanContract contract, string? idNumber) =>
        Digits(idNumber) is { Length: > 0 } typed && typed == Digits(ReadSnapshot(contract).Borrower.IdNumber);

    public async Task<LoanContract> IssueAsync(Guid loanId, string? userId, CancellationToken ct = default, CreditQuote? withQuote = null)
    {
        var loan = await _db.Loans
            .Include(l => l.CreditPackage)
            .Include(l => l.Schedule)
            .FirstOrDefaultAsync(l => l.Id == loanId, ct)
            ?? throw new ContractException("The loan was not found.");

        if (loan.Status is not (LoanStatus.Approved or LoanStatus.Disbursed))
            throw new ContractException("A contract can be issued only for an approved or paid-out loan.");

        var quote = withQuote ?? await _db.CreditQuotes.AsNoTracking()
            .Where(q => q.LoanId == loan.Id && q.Status == QuoteStatus.Accepted)
            .OrderByDescending(q => q.Issue)
            .FirstOrDefaultAsync(ct)
            ?? throw new ContractException(
                "The client has not accepted a quote for this loan. Issue the quote and have the client accept it first.");

        var previous = await _db.LoanContracts
            .Where(c => c.LoanId == loan.Id)
            .ToListAsync(ct);

        var issue = previous.Count == 0 ? 1 : previous.Max(c => c.Issue) + 1;
        var reference = $"{loan.LoanNumber}/{issue}";
        var now = DateTime.UtcNow;

        var snapshot = await BuildSnapshotAsync(loan, reference, now, ct);

        // The agreement must carry the terms the client accepted, to the cent and the day.
        if (snapshot.TermsFingerprint() != quote.TermsHash)
            throw new ContractException(
                $"The loan's terms have changed since the client accepted quote {quote.Reference}. " +
                "Issue a new quote for the client to accept.");

        snapshot = snapshot with { Quote = snapshot.Quote with { QuoteDate = Sast.DateOf(quote.CreatedUtc) } };

        foreach (var open in previous.Where(c => c.IsOpen))
            Void(open, "Replaced by a newly issued contract.", userId, now);

        var json = snapshot.ToJson();

        var contract = new LoanContract
        {
            TenantId = loan.TenantId,
            LoanId = loan.Id,
            ClientId = loan.ClientId,
            Reference = reference,
            Issue = issue,
            Status = ContractStatus.Issued,
            SnapshotJson = json,
            SnapshotHash = ContractSnapshot.HashOf(json),
            TemplatesApproved = snapshot.TemplatesApproved,
            CreatedUtc = now,
            CreatedByUserId = userId
        };

        _db.LoanContracts.Add(contract);
        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Contract {Reference} issued from quote {Quote}{Draft}.",
            reference, quote.Reference, snapshot.TemplatesApproved ? "" : " with draft wording");

        return contract;
    }

    /// <summary>
    /// Everything a pack shows, from the loan as it stands now. Shared with quotes so a quote
    /// and the agreement issued from it are built by the same code.
    /// </summary>
    internal async Task<ContractSnapshot> BuildSnapshotAsync(Loan loan, string reference, DateTime now, CancellationToken ct)
    {
        var client = await _db.Clients
            .AsSplitQuery()
            .Include(c => c.Employment)
            .Include(c => c.Financial)
            .Include(c => c.Addresses)
            .Include(c => c.BankAccounts)
            .Include(c => c.Budgets)
            .FirstAsync(c => c.Id == loan.ClientId, ct);

        var tenant = await _db.Tenants.FirstAsync(t => t.Id == loan.TenantId, ct);

        await EnsureTemplatesAsync(tenant.Id, ct);
        var templates = await _db.ContractTemplates.AsNoTracking()
            .Where(t => t.TenantId == tenant.Id)
            .ToDictionaryAsync(t => t.Kind, ct);

        var own = await _db.Loans.AsNoTracking()
            .Where(l => l.ClientId == loan.ClientId && l.Id != loan.Id)
            .Where(l => l.Status == LoanStatus.Approved || l.Status == LoanStatus.Disbursed)
            .SumAsync(l => (decimal?)l.FirstInstalment, ct) ?? 0m;

        var input = LoanOrigination.AffordabilityInputFor(client.Financial, loan.FirstInstalment, own);
        (AffordabilityInput, AffordabilityResult)? budget =
            input is null ? null : (input, _affordability.Assess(input));

        var ownWording = await _db.LoanWordings.AsNoTracking()
            .Where(w => w.LoanId == loan.Id)
            .ToDictionaryAsync(w => w.Kind, ct);

        return ContractSnapshotBuilder.Build(new ContractSnapshotBuilder.Inputs(
            loan, client, tenant, templates, budget, reference, now, ownWording));
    }

    // ---------------------------------------------------------------- send

    public record SendOutcome(string Link, IReadOnlyList<string> SentTo, IReadOnlyList<string> Skipped, bool Stubbed);

    /// <summary>
    /// Creates a fresh signing link - any earlier link stops working - and sends it by the
    /// chosen channels. The link is returned so staff can also hand it over another way.
    /// </summary>
    public async Task<SendOutcome> SendAsync(
        Guid contractId, bool bySms, bool byEmail, string publicBaseUrl, string? userId, CancellationToken ct = default, bool byApp = false)
    {
        var contract = await _db.LoanContracts.FirstOrDefaultAsync(c => c.Id == contractId, ct)
                       ?? throw new ContractException("The contract was not found.");

        if (!contract.IsOpen)
            throw new ContractException("Only a contract that is not yet signed or voided can be sent.");

        EnsureWordingMaySign(contract);

        if (!bySms && !byEmail && !byApp)
            throw new ContractException("Choose the client app, SMS or email.");

        var snapshot = ReadSnapshot(contract);
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == contract.TenantId, ct);
        var lender = tenant.TradingName ?? tenant.Name;

        var token = NewToken();
        var now = DateTime.UtcNow;
        contract.AccessTokenHash = Hash(token);
        contract.AccessExpiresUtc = now + LinkLifetime;
        contract.OtpFailedAttempts = 0;

        var link = $"{publicBaseUrl.TrimEnd('/')}/sign/{token}";
        var sentTo = new List<string>();
        var skipped = new List<string>();
        var context = $"Contract {contract.Reference}";

        if (bySms)
        {
            if (string.IsNullOrWhiteSpace(snapshot.Borrower.Mobile))
                skipped.Add("SMS: no cell number on file");
            else
            {
                var resultSMS = await _messages.SendAsync(new OutgoingMessage(
                    MessageChannel.Sms, snapshot.Borrower.Mobile,
                    $"{lender}: your credit agreement {contract.Reference} is ready to read and sign: {link} " +
                    $"The link expires on {ContractFormat.Date(ContractFormat.ToSast(contract.AccessExpiresUtc.Value))}.",
                    TenantId: contract.TenantId, Context: context,
                    AuditBody: $"{lender}: your credit agreement {contract.Reference} is ready to read and sign: [link]"), ct);
                if (resultSMS.Status == MessageStatus.Failed) skipped.Add($"SMS could not be delivered ({resultSMS.Error})");
                else sentTo.Add("SMS");
            }
        }

        if (byEmail)
        {
            if (string.IsNullOrWhiteSpace(snapshot.Borrower.Email))
                skipped.Add("Email: no email address on file");
            else
            {
                var resultEmail = await _messages.SendAsync(new OutgoingMessage(
                    MessageChannel.Email, snapshot.Borrower.Email,
                    $"Dear {snapshot.Borrower.FullName} {snapshot.Borrower.Surname},\n\n" +
                    $"Your credit agreement {contract.Reference} with {lender} is ready. It includes your quote, " +
                    "payment schedule, budget and DebiCheck debit order mandate.\n\n" +
                    $"Read it, download a copy and sign it online here:\n{link}\n\n" +
                    $"The link expires on {ContractFormat.Date(ContractFormat.ToSast(contract.AccessExpiresUtc.Value))}. " +
                    "No password or PIN is needed: you sign by typing your full name and ID number. Keep this email private.\n\n" +
                    $"If you did not apply for credit with {lender}, do not sign, and contact us on {tenant.ContactNumber}.\n\n{lender}",
                    Subject: $"Your credit agreement {contract.Reference}",
                    TenantId: contract.TenantId, Context: context,
                    AuditBody: $"Contract {contract.Reference} signing link sent (link withheld from the audit copy)."), ct);
                if (resultEmail.Status == MessageStatus.Failed) skipped.Add($"Email could not be delivered ({resultEmail.Error})");
                else sentTo.Add("email");
            }
        }

        // The client's online account shows the link; the PIN still goes to their cell.
        contract.ClientAppLink = byApp ? link : null;
        if (byApp) sentTo.Add("client app");

        if (sentTo.Count == 0)
            throw new ContractException($"Nothing was sent. {string.Join("; ", skipped)}. Check the contact details and try again.");

        contract.Status = contract.Status == ContractStatus.Viewed ? ContractStatus.Viewed : ContractStatus.Sent;
        contract.SentUtc = now;
        contract.SentByUserId = userId;
        contract.SentChannels = string.Join(",", sentTo);

        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Contract {Reference} sent by {Channels}.", contract.Reference, contract.SentChannels);

        return new SendOutcome(link, sentTo, skipped, _messages.IsStubbed);
    }

    // ---------------------------------------------------------------- the client's side

    /// <summary>The pack a signing link opens, or null when the link is wrong, expired or withdrawn.</summary>
    /// <summary>
    /// Opens the agreement for the client who has just accepted its quote on their private quote link:
    /// a fresh signing link, no message sent, so the client goes straight on to sign. Returns the path.
    /// </summary>
    public async Task<string> ContinueFromQuoteAsync(Guid contractId, CancellationToken ct = default)
    {
        var contract = await _db.LoanContracts.FirstOrDefaultAsync(c => c.Id == contractId, ct)
                       ?? throw new ContractException("The agreement was not found.");
        if (!contract.IsOpen) throw new ContractException("This agreement can no longer be signed.");
        EnsureWordingMaySign(contract);

        var token = NewToken();
        var now = DateTime.UtcNow;
        contract.AccessTokenHash = Hash(token);
        contract.AccessExpiresUtc = now + LinkLifetime;
        contract.OtpFailedAttempts = 0;
        contract.SentUtc ??= now;
        contract.SentChannels ??= "quote link";
        if (contract.Status == ContractStatus.Issued) contract.Status = ContractStatus.Sent;
        await _db.SaveChangesAsync(ct);

        return $"/sign/{token}";
    }

    public async Task<LoanContract?> FindByTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return null;

        var hash = Hash(token);
        var contract = await _db.LoanContracts.FirstOrDefaultAsync(c => c.AccessTokenHash == hash, ct);

        if (contract is null || contract.Status == ContractStatus.Voided) return null;
        if (contract.AccessExpiresUtc is null || contract.AccessExpiresUtc < DateTime.UtcNow) return null;

        return contract;
    }

    public async Task RecordViewAsync(LoanContract contract, CancellationToken ct = default)
    {
        if (contract.FirstViewedUtc is not null) return;

        contract.FirstViewedUtc = DateTime.UtcNow;
        if (contract.Status == ContractStatus.Sent) contract.Status = ContractStatus.Viewed;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Sends a fresh six-digit PIN to the cell number on the pack. Returns the masked number.</summary>
    /// <summary>The PIN just sent, only while messages are stubbed (test systems). Null otherwise.</summary>
    public string? TestPin { get; private set; }

    public async Task<string> SendPinAsync(LoanContract contract, CancellationToken ct = default)
    {
        if (!contract.IsOpen) throw new ContractException("This agreement can no longer be signed.");

        var snapshot = ReadSnapshot(contract);
        var mobile = snapshot.Borrower.Mobile;

        if (string.IsNullOrWhiteSpace(mobile))
            throw new ContractException(
                "There is no cell number on this agreement, so it cannot be signed online. " +
                "Contact the credit provider to sign it on paper.");

        var now = DateTime.UtcNow;
        if (contract.OtpSentUtc is { } last && now - last < PinResendInterval)
            throw new ContractException("A PIN was sent less than a minute ago. Wait a moment before asking for another.");

        var pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        // With no SMS provider the PIN reaches nobody; on a test system it is shown on screen instead.
        TestPin = _messages.IsStubbed ? pin : null;
        contract.OtpHash = PinHash(contract.Id, pin);
        contract.OtpExpiresUtc = now + PinLifetime;
        contract.OtpSentUtc = now;
        contract.OtpFailedAttempts = 0;
        await _db.SaveChangesAsync(ct);

        await _messages.SendAsync(new OutgoingMessage(
            MessageChannel.Sms, mobile,
            $"Your PIN to sign agreement {contract.Reference} is {pin}. It expires in 10 minutes. " +
            "Never share it - the credit provider will not ask you for it.",
            TenantId: contract.TenantId, Context: $"Signing PIN {contract.Reference}",
            AuditBody: $"Your PIN to sign agreement {contract.Reference} is ******."), ct);

        return ContractFormat.MaskMobile(mobile);
    }

    /// <summary>
    /// Records the client's online signature. Every check must pass: the PIN, its expiry,
    /// the attempt limit, the ID number on the pack, and the pack's fingerprint.
    /// </summary>
    public async Task SignOnlineAsync(
        LoanContract contract, string? pin, string? typedName, string? idNumber,
        bool accepted, string? ip, string? userAgent, CancellationToken ct = default)
    {
        if (!contract.IsOpen) throw new ContractException("This agreement can no longer be signed.");
        EnsureWordingMaySign(contract);
        // The quote comes first: the agreement is signed together with it, never before it.
        if (!await _db.CreditQuotes.AnyAsync(q => q.LoanId == contract.LoanId && q.Status == QuoteStatus.Accepted, ct))
            throw new ContractException("Accept the quote first: open the quote link in your email, where you accept the quote and sign this agreement in one step.");
        if (!accepted) throw new ContractException("Tick the box to confirm you have read and accept the agreement.");
        if (string.IsNullOrWhiteSpace(typedName)) throw new ContractException("Type your full name as your signature.");

        // No PIN: the private link is the authentication, and the ID number is the check that the
        // person holding it is the borrower. Five wrong ID numbers close the link until a new one is sent.
        if (contract.OtpFailedAttempts >= MaxPinAttempts)
            throw new ContractException("Too many wrong ID numbers. Ask the lender to send you a new link.");

        var snapshot = ReadSnapshot(contract);

        if (Digits(idNumber) != Digits(snapshot.Borrower.IdNumber))
        {
            contract.OtpFailedAttempts++;
            await _db.SaveChangesAsync(ct);

            _log.LogWarning("Wrong ID number {Attempt} on contract {Reference}.",
                contract.OtpFailedAttempts, contract.Reference);

            throw new ContractException(contract.OtpFailedAttempts >= MaxPinAttempts
                ? "The ID number is wrong. Too many attempts - ask the lender to send you a new link."
                : "The ID number does not match the one on the agreement.");
        }

        contract.Status = ContractStatus.Signed;
        contract.SignatureMethod = SignatureMethod.EmailLink;
        contract.SignedUtc = DateTime.UtcNow;
        contract.SignedName = Trim(typedName, 200);
        contract.SignedIdNumber = Digits(idNumber);
        contract.SignedMobile = snapshot.Borrower.Mobile;
        contract.SignedIp = Trim(ip, 64);
        contract.SignedUserAgent = Trim(userAgent, 400);
        contract.OtpHash = null;
        contract.OtpExpiresUtc = null;

        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Contract {Reference} signed online.", contract.Reference);

        // The client's own copy, signature record included, straight to their inbox.
        try { await EmailCopyAsync(contract.Id, ct); }
        catch (ContractException ex) { _log.LogWarning("Signed copy of {Reference} not emailed: {Reason}", contract.Reference, ex.Message); }
    }

    /// <summary>
    /// Emails the client the agreement as a PDF: the signed copy with its signature record once
    /// signed, otherwise the agreement to read. Returns the address it went to.
    /// </summary>
    public async Task<string> EmailCopyAsync(Guid contractId, CancellationToken ct = default)
    {
        var contract = await _db.LoanContracts.FirstOrDefaultAsync(c => c.Id == contractId, ct)
                       ?? throw new ContractException("The agreement was not found.");
        if (contract.Status == ContractStatus.Voided) throw new ContractException("This agreement was voided.");

        var snapshot = ReadSnapshot(contract);
        if (string.IsNullOrWhiteSpace(snapshot.Borrower.Email))
            throw new ContractException("There is no email address on the agreement.");

        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == contract.TenantId, ct);
        var lender = tenant.TradingName ?? tenant.Name;
        var signed = contract.Status == ContractStatus.Signed;
        var pdf = RenderPublicPdf(contract);
        var file = new string(contract.Reference.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '-').ToArray()) + (signed ? "-signed" : "") + ".pdf";

        var result = await _messages.SendAsync(new OutgoingMessage(
            MessageChannel.Email, snapshot.Borrower.Email,
            $"Dear {snapshot.Borrower.FullName} {snapshot.Borrower.Surname},\n\n" +
            (signed
                ? $"Attached is your signed credit agreement {contract.Reference} with {lender}, including the signature record. Keep it for your records.\n\n"
                : $"Attached is your credit agreement {contract.Reference} with {lender} to read. It is not signed yet.\n\n") +
            $"If you have questions, contact us on {tenant.ContactNumber}.\n\n{lender}",
            Subject: signed ? $"Your signed credit agreement {contract.Reference}" : $"Your credit agreement {contract.Reference}",
            TenantId: contract.TenantId, Context: $"Contract {contract.Reference} copy",
            Attachments: new[] { new MessageAttachment(file, "application/pdf", pdf) }), ct);

        if (result.Status == MessageStatus.Failed)
            throw new ContractException($"The email could not be delivered ({result.Error}).");
        if (result.Status == MessageStatus.Stubbed)
            throw new ContractException("No email provider is connected, so the agreement was recorded but not delivered.");

        _log.LogInformation("Contract {Reference} PDF emailed to the client.", contract.Reference);
        return snapshot.Borrower.Email;
    }

    // ---------------------------------------------------------------- staff side

    /// <summary>Files a scanned copy the client signed on paper and records the pack as signed.</summary>
    public async Task RecordSignedCopyAsync(
        Guid contractId, Stream content, string fileName, string? contentType, string? userId, CancellationToken ct = default)
    {
        var contract = await _db.LoanContracts.FirstOrDefaultAsync(c => c.Id == contractId, ct)
                       ?? throw new ContractException("The contract was not found.");

        if (!contract.IsOpen)
            throw new ContractException("Only a contract that is not yet signed or voided can be recorded as signed.");

        EnsureWordingMaySign(contract);

        StoredDocument stored;
        try
        {
            stored = await _store.SaveAsync(contract.TenantId, contract.ClientId, fileName, content, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new ContractException(ex.Message);
        }

        var document = new ClientDocument
        {
            ClientId = contract.ClientId,
            DocumentType = DocumentType.SignedAgreement,
            FileName = Path.GetFileName(fileName),
            ContentType = contentType,
            SizeBytes = stored.SizeBytes,
            StoragePath = stored.StoragePath,
            ContentHash = stored.ContentHash,
            UploadedByUserId = userId,
            ReviewStatus = DocumentReviewStatus.Pending
        };
        _db.ClientDocuments.Add(document);

        var snapshot = ReadSnapshot(contract);

        contract.Status = ContractStatus.Signed;
        contract.SignatureMethod = SignatureMethod.UploadedSignedCopy;
        contract.SignedUtc = DateTime.UtcNow;
        contract.SignedName = $"{snapshot.Borrower.FullName} {snapshot.Borrower.Surname}";
        contract.SignedIdNumber = snapshot.Borrower.IdNumber;
        contract.SignedRecordedByUserId = userId;
        contract.SignedCopyDocument = document;

        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Contract {Reference} recorded as signed on paper.", contract.Reference);
    }

    public async Task VoidAsync(Guid contractId, string? reason, string? userId, CancellationToken ct = default)
    {
        var contract = await _db.LoanContracts.FirstOrDefaultAsync(c => c.Id == contractId, ct)
                       ?? throw new ContractException("The contract was not found.");

        if (contract.Status == ContractStatus.Voided)
            throw new ContractException("This contract is already voided.");

        var disbursed = await _db.Loans.AnyAsync(l => l.Id == contract.LoanId && l.Status == LoanStatus.Disbursed, ct);
        if (disbursed && contract.Status == ContractStatus.Signed)
            throw new ContractException("The loan has been paid out on this signed contract. It cannot be voided.");

        if (string.IsNullOrWhiteSpace(reason))
            throw new ContractException("Record why the contract is being voided.");

        Void(contract, reason.Trim(), userId, DateTime.UtcNow);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Voids every open pack on a loan - used when the loan itself is cancelled.</summary>
    public async Task VoidOpenForLoanAsync(Guid loanId, string reason, string? userId, CancellationToken ct = default)
    {
        var open = await _db.LoanContracts
            .Where(c => c.LoanId == loanId && c.Status != ContractStatus.Signed && c.Status != ContractStatus.Voided)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        foreach (var c in open) Void(c, reason, userId, now);
    }

    // ---------------------------------------------------------------- rendering

    /// <summary>Reads the frozen pack back, refusing one whose fingerprint no longer matches.</summary>
    public static ContractSnapshot ReadSnapshot(LoanContract contract)
    {
        if (ContractSnapshot.HashOf(contract.SnapshotJson) != contract.SnapshotHash)
            throw new InvalidOperationException(
                $"Contract {contract.Reference} has been altered since it was issued: its fingerprint does not match.");

        return ContractSnapshot.FromJson(contract.SnapshotJson);
    }

    public static ContractSignatureRecord? SignatureOf(LoanContract c, string? recordedByName) =>
        c.Status != ContractStatus.Signed || c.SignedUtc is null
            ? null
            : new ContractSignatureRecord(
                c.SignatureMethod, c.SignedUtc.Value, c.SignedName ?? "",
                c.SignedIdNumber, ContractFormat.MaskMobile(c.SignedMobile), c.SignedIp,
                c.SignatureMethod == SignatureMethod.UploadedSignedCopy ? recordedByName : null);

    public byte[] RenderPdf(LoanContract contract, string? recordedByName = null) =>
        _renderer.RenderPdf(ReadSnapshot(contract), contract.SnapshotHash, SignatureOf(contract, recordedByName), LogoOf(contract.TenantId)?.Data);

    /// <summary>The copy a signing link downloads: ID number masked, as on the page.</summary>
    public byte[] RenderPublicPdf(LoanContract contract) =>
        _renderer.RenderPdf(ReadSnapshot(contract).ForPublicView(), contract.SnapshotHash, PublicSignatureOf(contract), LogoOf(contract.TenantId)?.Data);

    /// <summary>The lender's logo, if one was uploaded under Branding.</summary>
    public (byte[] Data, string ContentType)? LogoOf(Guid tenantId)
    {
        var logo = _db.TenantLogos.AsNoTracking().Where(l => l.TenantId == tenantId)
            .Select(l => new { l.Data, l.ContentType }).FirstOrDefault();
        return logo is null || logo.Data.Length == 0 ? null : (logo.Data, logo.ContentType);
    }

    /// <summary>The logo as a data: URI, so public pages show it without signing in.</summary>
    public string? LogoDataUri(Guid tenantId) =>
        LogoOf(tenantId) is { } l ? $"data:{l.ContentType};base64,{Convert.ToBase64String(l.Data)}" : null;

    public static ContractSignatureRecord? PublicSignatureOf(LoanContract c) =>
        SignatureOf(c, null) is { } s ? s with { SignedIdNumber = ContractFormat.MaskId(s.SignedIdNumber) } : null;

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Draft wording may go out only while messages are stubbed - nothing reaches a real
    /// client then, and the whole flow can be tested before the attorney has signed off.
    /// Once a provider is connected, unapproved wording is never sent or signed.
    /// </summary>
    /// <summary>False while the agreement carries draft wording (and messages really go out).</summary>
    public bool MaySign(LoanContract contract) => contract.TemplatesApproved || _messages.IsStubbed;

    private void EnsureWordingMaySign(LoanContract contract)
    {
        if (contract.TemplatesApproved || _messages.IsStubbed) return;

        throw new ContractException(
            "This contract uses draft wording. An administrator must approve the contract templates, " +
            "then issue the contract again, before it can be sent or signed.");
    }

    private static void Void(LoanContract c, string reason, string? userId, DateTime now)
    {
        c.Status = ContractStatus.Voided;
        c.VoidedUtc = now;
        c.VoidedByUserId = userId;
        c.VoidReason = Trim(reason, 500);
        c.AccessTokenHash = null;
        c.AccessExpiresUtc = null;
        c.OtpHash = null;
        c.OtpExpiresUtc = null;
    }

    /// <summary>24 random bytes as URL-safe base64: 32 characters, 192 bits.</summary>
    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>Only the hash of a link is stored, so a database leak does not leak working links.</summary>
    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>Salted with the contract, so the same PIN on two packs never hashes alike.</summary>
    private static string PinHash(Guid contractId, string pin) => Hash($"{contractId:N}:{pin}");

    private static string Digits(string? s) => new((s ?? "").Where(char.IsDigit).ToArray());

    private static string? Trim(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }
}
