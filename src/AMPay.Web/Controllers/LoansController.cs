using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Contracts;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using AMPay.Web.Models;
using AMPay.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>
/// Credit origination: quoting, submitting and deciding loans.
/// <para>
/// A loan is raised only against an onboarded client - one whose identity document and
/// payslip a reviewer has accepted. It is never part of capture. The operator supplies the
/// amount, the number of instalments and the package; the pricing engine produces every
/// other figure, and the affordability assessment is run and recorded before anyone can
/// approve it.
/// </para>
/// <para>
/// Capturers quote and submit. Only an administrator approves, declines or disburses.
/// </para>
/// </summary>
[Authorize]
public class LoansController : Controller
{
    private const string ReadRoles =
        AppRoles.SuperAdmin + "," + AppRoles.TenantAdmin + "," + AppRoles.Capturer + "," + AppRoles.Viewer;

    private readonly AppDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly ILoanPricingService _pricing;
    private readonly IAffordabilityService _affordability;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ContractService _contracts;
    private readonly QuoteService _quotes;
    private readonly LoanLedgerService _ledger;
    private readonly PricingContext _pricingContext;
    private readonly ILogger<LoansController> _log;
    private readonly RegulatoryCapsProvider _caps;

    public LoansController(
        AppDbContext db,
        ICurrentTenant tenant,
        ILoanPricingService pricing,
        IAffordabilityService affordability,
        UserManager<ApplicationUser> users,
        ContractService contracts,
        QuoteService quotes,
        LoanLedgerService ledger,
        PricingContext pricingContext,
        ILogger<LoansController> log,
        RegulatoryCapsProvider caps)
    {
        _caps = caps;
        _db = db;
        _tenant = tenant;
        _pricing = pricing;
        _affordability = affordability;
        _users = users;
        _contracts = contracts;
        _quotes = quotes;
        _ledger = ledger;
        _pricingContext = pricingContext;
        _log = log;
    }

    // ---------------------------------------------------------------- the loan book

    [Authorize(Roles = ReadRoles)]
    public async Task<IActionResult> Index(LoanStatus? status, string? filter)
    {
        ViewData["Title"] = "Loans";
        await _tenant.LoadAsync();

        var query = _db.Loans.AsNoTracking().AsQueryable();

        if (_tenant.TenantId is not null)
            query = query.Where(l => l.TenantId == _tenant.TenantId);
        else if (!_tenant.IsPlatformUser)
            return Forbid();

        if (status is not null) query = query.Where(l => l.Status == status);
        ViewBag.Status = status;

        // The dashboard's "needs action" cards land here.
        var today = Sast.DateOf(DateTime.UtcNow);
        switch (filter)
        {
            case "failed":
                query = query.Where(l => l.Status == LoanStatus.Disbursed &&
                                         l.Collections.Any(c => c.Status == CollectionStatus.Failed && c.RecoveredByCollectionId == null));
                break;
            case "arrears":
                query = query.Where(l => l.Status == LoanStatus.Disbursed &&
                                         l.Schedule.Any(s => s.DueDate < today && s.PaidAmount < s.InstalmentTotal));
                break;
            default:
                filter = null;
                break;
        }
        ViewBag.Filter = filter;

        var rows = await query
            .OrderByDescending(l => l.CreatedUtc)
            .Take(500)
            .Select(l => new LoanRow
            {
                Id = l.Id,
                LoanNumber = l.LoanNumber,
                ClientId = l.ClientId,
                ClientName = l.Client!.FirstName + " " + l.Client.Surname,
                ClientNumber = l.Client.ClientNumber,
                PackageName = l.CreditPackage!.Name,
                Principal = l.Principal,
                FirstInstalment = l.FirstInstalment,
                NumberOfInstalments = l.NumberOfInstalments,
                Status = l.Status,
                Affordability = l.Assessments
                    .OrderByDescending(a => a.AssessedUtc)
                    .Select(a => (AffordabilityOutcome?)a.Outcome)
                    .FirstOrDefault(),
                CreatedUtc = l.CreatedUtc
            })
            .ToListAsync();

        return View(rows);
    }

    // ---------------------------------------------------------------- raising a loan

    [HttpGet]
    [Authorize(Policy = AppPolicies.CanCapture)]
    public async Task<IActionResult> Create(Guid clientId)
    {
        ViewData["Title"] = "Raise a loan";

        var client = await LoadClientAsync(clientId);
        if (client is null) return NotFound();

        var blockers = ReasonsCannotBorrow(client);
        if (blockers.Count > 0)
            return RefuseCannotBorrow(client, blockers);

        var packages = await PackagesForAsync(client.TenantId);
        if (packages.Count == 0)
        {
            TempData["Error"] =
                "No credit package is available for this customer, so no loan can be priced. " +
                "The AM-Pay platform administrator sets pricing under Administration → Credit packages.";
            return RedirectToAction("Details", "Clients", new { id = clientId });
        }

        var model = new LoanCreateModel
        {
            ClientId = client.Id,
            ClientName = client.FullName,
            ClientNumber = client.ClientNumber,
            Packages = packages,
            HasFinancials = HasIncome(client.Financial),
            CreditPackageId = null,
            FirstCollectionDate = LoanOrigination.DefaultFirstCollectionDate(
                client.Employment?.SalaryDay, DateTime.Today)
        };

        return View(model);
    }

    /// <summary>
    /// Prices a loan without saving anything. Called as the operator types, so that the
    /// instalment and total cost are in front of them before they commit to a figure.
    /// </summary>
    [HttpGet]
    [Authorize(Policy = AppPolicies.CanCapture)]
    public async Task<IActionResult> Quote(
        Guid clientId, Guid? packageId, decimal principal, int instalments, DateTime? firstCollection)
    {
        var client = await LoadClientAsync(clientId);
        if (client is null) return NotFound();

        // The amount and period decide the package, never the person typing (charge notes, section 10).
        var (package, packageError) = await ChoosePackageAsync(client.TenantId, principal, instalments);
        if (package is null)
            return Json(new LoanQuoteView { Ok = false, Error = packageError });

        var first = firstCollection ?? LoanOrigination.DefaultFirstCollectionDate(
            client.Employment?.SalaryDay, DateTime.Today);

        var (quote, error) = await TryQuoteAsync(client.TenantId, client.Id, package, principal, instalments, first);
        if (quote is null)
            return Json(new LoanQuoteView { Ok = false, Error = error });

        var view = ToView(quote);
        view.PackageId = package.Id;
        view.PackageName = package.Name;

        var input = LoanOrigination.AffordabilityInputFor(
            client.Financial, quote.FirstInstalment, await OwnInstalmentsAsync(client.Id, excludingLoanId: null));
        if (input is not null)
        {
            var result = _affordability.Assess(input);
            view.Affordability = new LoanQuoteView.AffordabilityView
            {
                Outcome = result.Outcome.ToString(),
                Reasoning = result.Reasoning,
                DiscretionaryIncome = result.DiscretionaryIncome,
                SurplusAfterInstalment = result.SurplusAfterInstalment,
                UtilisationRatio = result.UtilisationRatio,
                MaximumAffordableInstalment = result.MaximumAffordableInstalment
            };
        }

        return Json(view);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanCapture)]
    public async Task<IActionResult> Create(LoanCreateModel model)
    {
        ViewData["Title"] = "Raise a loan";

        var client = await LoadClientAsync(model.ClientId);
        if (client is null) return NotFound();

        // Re-checked on submit: a document could have been rejected while the form was open.
        var blockers = ReasonsCannotBorrow(client);
        if (blockers.Count > 0)
            return RefuseCannotBorrow(client, blockers);

        CreditPackage? package = null;
        if (model.Principal is { } amount && model.NumberOfInstalments is { } months)
        {
            var (chosen, packageError) = await ChoosePackageAsync(client.TenantId, amount, months);
            package = chosen;
            if (package is null) ModelState.AddModelError(nameof(model.CreditPackageId), packageError!);
            else model.CreditPackageId = package.Id;
        }

        LoanQuote? quote = null;
        if (ModelState.IsValid && package is not null)
        {
            var (q, error) = await TryQuoteAsync(client.TenantId, client.Id, package, model.Principal!.Value,
                model.NumberOfInstalments!.Value, model.FirstCollectionDate!.Value);

            quote = q;
            if (quote is null) ModelState.AddModelError(string.Empty, error!);
        }

        // Affordability is not optional. s81 of the NCA makes an advance reckless if the
        // assessment was not done, so a loan with no income on file cannot even be submitted.
        var input = quote is null
            ? null
            : LoanOrigination.AffordabilityInputFor(
                client.Financial, quote.FirstInstalment, await OwnInstalmentsAsync(client.Id, excludingLoanId: null));

        var result = input is null ? null : _affordability.Assess(input);

        if (quote is not null && (result is null || result.Outcome == AffordabilityOutcome.Insufficient))
            ModelState.AddModelError(string.Empty,
                "Affordability cannot be assessed: this client has no income on file. " +
                "Capture gross and net monthly income on the Financial step first.");

        if (!ModelState.IsValid)
        {
            await RepopulateAsync(model, client);
            return View(model);
        }

        var userId = _users.GetUserId(User);

        var loan = new Loan
        {
            TenantId = client.TenantId,
            ClientId = client.Id,
            CreditPackageId = package!.Id,
            Status = LoanStatus.PendingApproval,
            Frequency = DebitFrequency.Monthly,
            TrackingDays = model.TrackingDays,
            AgreementDate = DateTime.Today,
            CreatedByUserId = userId
        };

        var schedule = LoanOrigination.ApplyQuote(loan, quote!);
        loan.CollectionDay = LoanOrigination.CollectionDayFor(loan.FirstCollectionDate!.Value);

        _db.Loans.Add(loan);
        _db.LoanScheduleEntries.AddRange(schedule);
        _db.AffordabilityAssessments.Add(LoanOrigination.ToAssessment(loan.Id, input!, result!, userId));

        await SaveWithLoanNumberAsync(loan);

        _log.LogInformation(
            "Loan {LoanNumber} raised for client {ClientNumber}: {Principal} over {Term} months, affordability {Outcome}.",
            loan.LoanNumber, client.ClientNumber, loan.Principal, loan.NumberOfInstalments, result!.Outcome);

        TempData[result.Outcome == AffordabilityOutcome.Pass ? "Success" : "Info"] =
            result.Outcome switch
            {
                AffordabilityOutcome.Pass =>
                    $"Loan {loan.LoanNumber} submitted for approval.",
                AffordabilityOutcome.Marginal =>
                    $"Loan {loan.LoanNumber} submitted. Affordability is marginal, so the approver " +
                    "must record a reason to proceed.",
                _ =>
                    $"Loan {loan.LoanNumber} submitted, but the client failed the affordability " +
                    "assessment. It can only be approved with a recorded override."
            };

        return RedirectToAction(nameof(Details), new { id = loan.Id });
    }

    // ---------------------------------------------------------------- one loan

    [Authorize(Roles = ReadRoles)]
    public async Task<IActionResult> Details(Guid id)
    {
        var loan = await _db.Loans
            .AsNoTracking()
            .Include(l => l.Client)
            .Include(l => l.CreditPackage)
            .Include(l => l.Mandate)
            .Include(l => l.Schedule.OrderBy(s => s.InstalmentNumber))
            .Include(l => l.Assessments)
            .Include(l => l.Collections)
            .FirstOrDefaultAsync(l => l.Id == id);

        if (loan is null) return NotFound();

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(loan.TenantId);

        ViewData["Title"] = loan.LoanNumber;

        // Completed Pay Now checkouts from this client that no loan has claimed yet.
        ViewBag.UnappliedPayNow = loan.Status == LoanStatus.Disbursed
            ? await _db.PayNowTransactions.AsNoTracking()
                .Where(p => p.TenantId == loan.TenantId && p.ClientId == loan.ClientId &&
                            p.Status == PaymentStatus.Complete &&
                            !_db.LoanCollections.Any(c => c.PayNowTransactionId == p.Id))
                .OrderByDescending(p => p.CompletedUtc)
                .ToListAsync()
            : new List<PayNowTransaction>();

        ViewBag.PayOutProblem = loan.Status == LoanStatus.Approved
            ? AMPay.Web.Services.MandateGate.PayOutProblem(loan.Mandate,
                loan.Mandate is { MandateType: MandateType.NetcashEMandate } m0
                    ? await AMPay.Web.Services.MandateGate.PendingDebiCheckAsync(_db, loan.TenantId, m0.AccountReference) : null)
            : null;

        var userIds = new[] { loan.CreatedByUserId, loan.DecidedByUserId, loan.DisbursedByUserId }
            .Concat(loan.Assessments.Select(a => a.OverriddenByUserId))
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct()
            .ToList();

        ViewBag.UserNames = await _db.Users
            .Where(u => userIds.Contains(u.Id.ToString()))
            .ToDictionaryAsync(u => u.Id.ToString(), u => u.FullName ?? u.Email ?? "Unknown");

        var canDecide = User.IsInRole(AppRoles.SuperAdmin) || User.IsInRole(AppRoles.TenantAdmin);
        ViewBag.CanDecide = canDecide;
        ViewBag.CanCapture = canDecide || User.IsInRole(AppRoles.Capturer);

        var contracts = await _db.LoanContracts.AsNoTracking()
            .Where(c => c.LoanId == loan.Id)
            .OrderByDescending(c => c.Issue)
            .ToListAsync();

        var quotes = await _db.CreditQuotes
            .Where(q => q.LoanId == loan.Id)
            .OrderByDescending(q => q.Issue)
            .ToListAsync();
        foreach (var q in quotes) await _quotes.ExpireIfDueAsync(q);

        var lender = await _db.Tenants.Where(t => t.Id == loan.TenantId)
            .Select(t => t.TradingName ?? t.Name).FirstAsync();

        ViewBag.Quotes = new LoanQuotesPanel
        {
            LoanId = loan.Id,
            LoanStatus = loan.Status,
            Quotes = quotes,
            Lender = lender,
            CanCapture = (bool)ViewBag.CanCapture,
            CanDecide = canDecide,
            MessagesStubbed = _quotes.MessagesAreStubbed,
            AgreementSigned = contracts.Any(c => c.Status == ContractStatus.Signed)
        };

        ViewBag.MandateGate = await AMPay.Web.Services.MandateGate.ForAsync(_db, loan);
        ViewBag.DebiCheckProblem = await AMPay.Web.Services.MandateGate.DebiCheckProblemAsync(_db, loan);
        ViewBag.PendingDebiCheck = loan.Mandate is { MandateType: MandateType.NetcashEMandate } em
            ? await AMPay.Web.Services.MandateGate.PendingDebiCheckAsync(_db, loan.TenantId, em.AccountReference) : null;
        if (loan.DisbursedUtc is not null && loan.Status is LoanStatus.Disbursed or LoanStatus.Settled or LoanStatus.WrittenOff)
        {
            var today = AMPay.Domain.Reporting.Sast.DateOf(DateTime.UtcNow);
            var notices = await _db.ClientMessages.AsNoTracking()
                .Where(m => m.LoanId == loan.Id && (m.Code == "L4" || m.Code == "L5") && m.Status != ClientMessageStatus.Cancelled)
                .OrderByDescending(m => m.CreatedUtc).ToListAsync();
            var account = await AMPay.Infrastructure.Credit.LoanAccounts.ForAsync(_db, loan, today);
            var l4 = notices.FirstOrDefault(m => m.Code == "L4");
            var l5 = notices.FirstOrDefault(m => m.Code == "L5");
            ViewBag.Account = new AccountTodayPanel
            {
                LoanId = loan.Id, Version = loan.PricingVersion, Status = loan.Status, View = account,
                Hold = loan.CollectionHold, HoldNote = loan.CollectionHoldNote, HoldUtc = loan.CollectionHoldUtc,
                DefaultNotice = l4, ListingNotice = l5,
                EarliestLegalAction = AMPay.Domain.Messaging.MessageRules.EarliestLegalAction(account.DefaultFrom, l4?.DeliveredOn),
                EarliestListing = AMPay.Domain.Messaging.MessageRules.EarliestListing(l5?.DeliveredOn),
                Charges = await _db.LoanCharges.AsNoTracking().Where(c => c.LoanId == loan.Id).OrderBy(c => c.ChargeDate).ToListAsync(),
                CanManage = User.IsInRole(AppRoles.SuperAdmin) || User.IsInRole(AppRoles.TenantAdmin)
            };
        }

        ViewBag.Settlements = await _db.SettlementQuotes.AsNoTracking()
            .Where(q => q.LoanId == loan.Id).OrderByDescending(q => q.Issue).ToListAsync();
        ViewBag.Contracts = new LoanContractsPanel
        {
            LoanId = loan.Id,
            LoanStatus = loan.Status,
            Contracts = contracts,
            CanCapture = (bool)ViewBag.CanCapture,
            CanDecide = canDecide,
            QuoteAccepted = quotes.Any(q => q.Status == QuoteStatus.Accepted)
        };

        return View(loan);
    }

    // ---------------------------------------------------------------- the decision

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanApproveCredit)]
    public async Task<IActionResult> Approve(Guid id, string? overrideReason)
    {
        var loan = await LoadForDecisionAsync(id);
        if (loan is null) return NotFound();

        if (loan.Status != LoanStatus.PendingApproval)
            return Refuse(id, "Only a loan awaiting approval can be approved.");

        var userId = _users.GetUserId(User);

        // Re-assessed now, not trusted from submission. The NCA test applies when the
        // agreement is entered into, and a lot can change between submitting and deciding -
        // most obviously another loan to the same client being approved in between, which
        // the submission-time assessment knew nothing about.
        var financial = await _db.ClientFinancials.AsNoTracking()
            .FirstOrDefaultAsync(f => f.ClientId == loan.ClientId);

        var input = LoanOrigination.AffordabilityInputFor(
            financial, loan.FirstInstalment, await OwnInstalmentsAsync(loan.ClientId, excludingLoanId: loan.Id));

        if (input is null)
            return Refuse(id, "This client no longer has income on file, so affordability cannot be assessed.");

        var result = _affordability.Assess(input);
        var previous = loan.Assessments.OrderByDescending(a => a.AssessedUtc).FirstOrDefault();

        var assessment = previous;
        var changed = previous is null ||
                      previous.Outcome != result.Outcome ||
                      previous.DiscretionaryIncome != result.DiscretionaryIncome;

        if (changed)
        {
            // Through the DbSet: a keyed child attached via a tracked parent's navigation
            // would be treated as an existing row and UPDATEd.
            assessment = LoanOrigination.ToAssessment(loan.Id, input, result, userId);
            _db.AffordabilityAssessments.Add(assessment);
        }

        if (result.Outcome == AffordabilityOutcome.Insufficient)
        {
            await _db.SaveChangesAsync();
            return Refuse(id, "Affordability cannot be assessed: this client has no income on file.");
        }

        // Marginal and Fail are not forbidden, but approving one is a decision somebody has to
        // own - in writing, with their name on it.
        if (assessment!.Outcome != AffordabilityOutcome.Pass)
        {
            if (string.IsNullOrWhiteSpace(overrideReason))
            {
                // Keep the fresh assessment even though nothing is approved, so the approver
                // sees on the page what they are being asked to override.
                if (changed) await _db.SaveChangesAsync();

                var verdict = assessment.Outcome == AffordabilityOutcome.Marginal
                    ? "Affordability is marginal"
                    : "The client does not pass the affordability assessment";

                return Refuse(id, changed && previous is not null
                    ? $"Affordability has changed since this loan was submitted. {verdict} " +
                      "now - see the updated assessment below. Record why it should be approved anyway."
                    : $"{verdict}. Record why this loan should be approved anyway.");
            }

            assessment.WasOverridden = true;
            assessment.OverrideReason = overrideReason.Trim();
            assessment.OverriddenByUserId = userId;
        }

        loan.Status = LoanStatus.Approved;
        loan.DecidedUtc = DateTime.UtcNow;
        loan.DecidedByUserId = userId;
        loan.DecisionNotes = string.IsNullOrWhiteSpace(overrideReason) ? null : overrideReason.Trim();

        await _db.SaveChangesAsync();

        _log.LogInformation("Loan {LoanNumber} approved{Override}.",
            loan.LoanNumber, assessment.WasOverridden ? " with an affordability override" : "");

        TempData["Success"] =
            $"Loan {loan.LoanNumber} approved. Originate the DebiCheck mandate, then mark it disbursed.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanApproveCredit)]
    public async Task<IActionResult> Decline(Guid id, string? reason)
    {
        var loan = await LoadForDecisionAsync(id);
        if (loan is null) return NotFound();

        if (loan.Status != LoanStatus.PendingApproval)
            return Refuse(id, "Only a loan awaiting approval can be declined.");

        // A declined applicant is entitled to know why (NCA s62), so the reason is required.
        if (string.IsNullOrWhiteSpace(reason))
            return Refuse(id, "Record the reason for declining.");

        loan.Status = LoanStatus.Declined;
        loan.DecidedUtc = DateTime.UtcNow;
        loan.DecidedByUserId = _users.GetUserId(User);
        loan.DecisionNotes = reason.Trim();

        await _db.SaveChangesAsync();

        _log.LogInformation("Loan {LoanNumber} declined.", loan.LoanNumber);

        TempData["Success"] = $"Loan {loan.LoanNumber} declined.";
        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>
    /// Records that the money has been paid out. This does not move any money - the payout
    /// itself happens outside AM-Pay for now - it records that it happened, which is what
    /// makes the client Active and the loan collectable.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanApproveCredit)]
    public async Task<IActionResult> Disburse(Guid id, bool payOutException = false, string? exceptionReason = null,
        bool acceptRisk = false)
    {
        var loan = await LoadForDecisionAsync(id);
        if (loan is null) return NotFound();

        if (loan.Status != LoanStatus.Approved)
            return Refuse(id, "Only an approved loan can be marked as disbursed.");

        // The client agrees before the money moves - never the other way round.
        var signed = await _db.LoanContracts.AnyAsync(c => c.LoanId == loan.Id && c.Status == ContractStatus.Signed);
        if (!signed)
            return Refuse(id, "The client has not signed the credit agreement yet. Issue the contract, send it, and " +
                              "pay out only once it shows as signed.");

        // The client's bank approves the DebiCheck before the money moves. Anything else is a
        // manager's exception: a reason, an acknowledged warning, and a record of who and why.
        var current = loan.MandateId is null ? null
            : await _db.Mandates.AsNoTracking().FirstOrDefaultAsync(m => m.Id == loan.MandateId);
        var pending = current is { MandateType: MandateType.NetcashEMandate }
            ? await AMPay.Web.Services.MandateGate.PendingDebiCheckAsync(_db, loan.TenantId, current.AccountReference) : null;
        var payOutProblem = AMPay.Web.Services.MandateGate.PayOutProblem(current, pending);
        if (payOutProblem is not null)
        {
            if (!payOutException)
                return Refuse(id, payOutProblem + " A manager can still pay out as an exception, with a reason.");
            var exceptionProblem = AMPay.Web.Services.MandateGate.ExceptionProblem(exceptionReason, acceptRisk);
            if (exceptionProblem is not null)
                return Refuse(id, exceptionProblem);

            loan.PaidOutWithoutDebiCheck = true;
            loan.PayOutExceptionReason = exceptionReason!.Trim();
        }

        loan.Status = LoanStatus.Disbursed;
        loan.DisbursedUtc = DateTime.UtcNow;
        loan.DisbursedByUserId = _users.GetUserId(User);

        var client = await _db.Clients.FirstAsync(c => c.Id == loan.ClientId);
        if (client.Status == ClientStatus.Onboarded)
        {
            client.Status = ClientStatus.Active;
            client.UpdatedUtc = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();

        if (loan.PaidOutWithoutDebiCheck)
        {
            _log.LogWarning("Loan {LoanNumber} paid out WITHOUT an approved DebiCheck by user {UserId} (manager exception).",
                loan.LoanNumber, loan.DisbursedByUserId);
            TempData["Warning"] = $"Loan {loan.LoanNumber} marked as disbursed WITHOUT an approved DebiCheck. " +
                                  "The exception and your reason are recorded on the loan. Get the DebiCheck approved as soon as possible: " +
                                  "until then nothing guarantees the instalments can be collected.";
        }
        else
        {
            _log.LogInformation("Loan {LoanNumber} disbursed; client {ClientNumber} is active.",
                loan.LoanNumber, client.ClientNumber);
            TempData["Success"] = $"Loan {loan.LoanNumber} marked as disbursed. It collects by the approved DebiCheck.";
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanCapture)]
    public async Task<IActionResult> Cancel(Guid id)
    {
        var loan = await LoadForDecisionAsync(id);
        if (loan is null) return NotFound();

        if (loan.Status is not (LoanStatus.PendingApproval or LoanStatus.Approved))
            return Refuse(id, "Only a loan that has not been disbursed can be cancelled.");

        loan.Status = LoanStatus.Cancelled;
        await _contracts.VoidOpenForLoanAsync(loan.Id, "The loan was cancelled.", _users.GetUserId(User));
        await _quotes.VoidOpenForLoanAsync(loan.Id, "The loan was cancelled.", _users.GetUserId(User));
        await _db.SaveChangesAsync();

        TempData["Success"] = $"Loan {loan.LoanNumber} cancelled.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // ---------------------------------------------------------------- money in, and write-off

    /// <summary>
    /// Records a payment received outside DebiCheck: cash, an EFT into the lender's account, or
    /// a Pay Now checkout the client made. Owners only - this is money on the books.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanApproveCredit)]
    public async Task<IActionResult> RecordPayment(Guid id, RecordPaymentModel model)
    {
        var loan = await LoadForDecisionAsync(id);
        if (loan is null) return NotFound();

        var channel = CollectionChannel.Manual;
        var amount = model.Amount ?? 0m;
        var reference = model.Reference;
        DateTime receivedUtc;

        if (model.PayNowTransactionId is { } payNowId)
        {
            var payment = await _db.PayNowTransactions.AsNoTracking().FirstOrDefaultAsync(p =>
                p.Id == payNowId && p.TenantId == loan.TenantId && p.ClientId == loan.ClientId &&
                p.Status == PaymentStatus.Complete);
            if (payment is null)
                return Refuse(id, "That Pay Now payment is not a completed payment from this client.");
            if (await _db.LoanCollections.AnyAsync(c => c.PayNowTransactionId == payNowId))
                return Refuse(id, "That Pay Now payment has already been applied to a loan.");

            channel = CollectionChannel.PayNow;
            amount = payment.Amount;
            reference = payment.PaymentReference;
            receivedUtc = payment.CompletedUtc ?? DateTime.UtcNow;
        }
        else
        {
            var today = Sast.DateOf(DateTime.UtcNow);
            var date = (model.ReceivedOn ?? today).Date;
            if (date > today)
                return Refuse(id, "The date received cannot be in the future.");
            if (loan.DisbursedUtc is { } paidOut && date < Sast.DateOf(paidOut))
                return Refuse(id, "The date received is before the loan was paid out.");

            receivedUtc = date == today ? DateTime.UtcNow : Sast.StartUtc(date).AddHours(12);
        }

        var error = await _ledger.RecordPaymentAsync(loan, channel, amount, receivedUtc, reference, model.Notes,
            _users.GetUserId(User), model.PayNowTransactionId);
        if (error is not null) return Refuse(id, error);

        _log.LogInformation("{Channel} payment of {Amount} recorded on loan {LoanNumber}.", channel, amount, loan.LoanNumber);

        TempData["Success"] = loan.Status == LoanStatus.Settled
            ? $"Payment of R {amount:N2} recorded. {loan.LoanNumber} is paid in full and now settled."
            : $"Payment of R {amount:N2} recorded on {loan.LoanNumber}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanApproveCredit)]
    public async Task<IActionResult> WriteOff(Guid id, string? reason)
    {
        var loan = await LoadForDecisionAsync(id);
        if (loan is null) return NotFound();

        var error = await _ledger.WriteOffAsync(loan, reason, _users.GetUserId(User));
        if (error is not null) return Refuse(id, error);

        _log.LogInformation("Loan {LoanNumber} written off with {Amount} outstanding.", loan.LoanNumber, loan.WrittenOffAmount);

        TempData["Success"] = $"{loan.LoanNumber} written off with R {loan.WrittenOffAmount:N2} outstanding.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // ---------------------------------------------------------------- helpers

    private async Task<(LoanQuote? Quote, string? Error)> TryQuoteAsync(
        Guid tenantId, Guid clientId, CreditPackage package, decimal principal, int instalments, DateTime firstCollection)
    {
        try
        {
            var request = await _pricingContext.RequestAsync(tenantId, clientId, principal, instalments, firstCollection);
            return (_pricing.Quote(request, package), null);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            // The framework appends " (Parameter 'request')" - useful in a log, noise on screen.
            var message = ex.Message;
            var cut = message.IndexOf(" (Parameter", StringComparison.Ordinal);
            return (null, cut > 0 ? message[..cut] : message);
        }
        catch (InvalidOperationException ex)
        {
            return (null, ex.Message);
        }
    }

    private static LoanQuoteView ToView(LoanQuote q) => new()
    {
        Ok = true,
        Principal = q.Principal,
        NumberOfInstalments = q.NumberOfInstalments,
        MonthlyInterestRate = q.MonthlyInterestRate,
        MonthlyServiceFee = q.MonthlyServiceFee,
        CreditLifeRate = q.CreditLifeRate,
        InitiationFee = q.InitiationFee,
        CapitalisedAmount = q.CapitalisedAmount,
        FirstInstalment = q.FirstInstalment,
        FinalInstalment = q.FinalInstalment,
        TotalInterest = q.TotalInterest,
        TotalServiceFees = q.TotalServiceFees,
        TotalCreditLife = q.TotalCreditLife,
        TotalRepayable = q.TotalRepayable,
        TotalCostOfCredit = q.TotalCostOfCredit,
        Notices = q.Notices.ToList(),
        Schedule = q.Schedule.ToList()
    };

    /// <summary>
    /// Assigns the next loan number and saves. Two operators submitting at the same instant
    /// can both pick the same number; the unique index turns that into an exception, and
    /// the loser simply takes the next one.
    /// </summary>
    private async Task SaveWithLoanNumberAsync(Loan loan)
    {
        const int attempts = 3;

        for (var attempt = 1; ; attempt++)
        {
            var highest = await _db.Loans.AsNoTracking()
                .Where(l => l.TenantId == loan.TenantId && l.LoanNumber.StartsWith(LoanOrigination.LoanNumberPrefix))
                .OrderByDescending(l => l.LoanNumber)
                .Select(l => l.LoanNumber)
                .FirstOrDefaultAsync();

            loan.LoanNumber = LoanOrigination.NextLoanNumber(highest);

            try
            {
                await _db.SaveChangesAsync();
                return;
            }
            catch (DbUpdateException ex) when (attempt < attempts && IsDuplicateKey(ex))
            {
                _log.LogWarning("Loan number {LoanNumber} was taken concurrently; retrying.", loan.LoanNumber);
            }
        }
    }

    private static bool IsDuplicateKey(DbUpdateException ex) =>
        ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 };

    private async Task<Client?> LoadClientAsync(Guid id)
    {
        var client = await _db.Clients
            .AsNoTracking()
            .Include(c => c.Financial)
            .Include(c => c.Employment)
            .Include(c => c.Documents)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (client is null) return null;

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(client.TenantId);

        return client;
    }

    /// <summary>
    /// What the client already repays this lender each month on other live loans. The
    /// first instalment is used because it is the largest - see <see cref="Loan.FirstInstalment"/>.
    /// </summary>
    private async Task<decimal> OwnInstalmentsAsync(Guid clientId, Guid? excludingLoanId) =>
        await _db.Loans.AsNoTracking()
            .Where(l => l.ClientId == clientId && (excludingLoanId == null || l.Id != excludingLoanId))
            .Where(l => l.Status == LoanStatus.Approved || l.Status == LoanStatus.Disbursed)
            .SumAsync(l => (decimal?)l.FirstInstalment) ?? 0m;

    private async Task<Loan?> LoadForDecisionAsync(Guid id)
    {
        var loan = await _db.Loans
            .Include(l => l.Assessments)
            .FirstOrDefaultAsync(l => l.Id == id);

        if (loan is null) return null;

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(loan.TenantId);

        return loan;
    }

    /// <summary>
    /// Pauses (or resumes) collection messages: debt review, a dispute, handed to attorneys, or
    /// the client has died. Payment and late-payment messages stop while paused.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.TenantAdministration)]
    public async Task<IActionResult> SetCollectionHold(Guid id, CollectionHold hold, string? note)
    {
        var loan = await _db.Loans.FirstOrDefaultAsync(l => l.Id == id);
        if (loan is null) return NotFound();
        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(loan.TenantId);

        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (hold != CollectionHold.None && (note is null || note.Length < 5))
        {
            TempData["Error"] = "Say why collection is paused (at least 5 characters): the debt counsellor, the dispute, the attorney.";
            return RedirectToAction(nameof(Details), new { id });
        }
        loan.CollectionHold = hold;
        loan.CollectionHoldNote = note is null ? null : note[..Math.Min(note.Length, 500)];
        loan.CollectionHoldUtc = DateTime.UtcNow;

        // Messages waiting to go that the pause stops are cancelled now, not just skipped later.
        if (hold != CollectionHold.None)
        {
            var waiting = await _db.ClientMessages.Where(m => m.LoanId == id &&
                (m.Status == ClientMessageStatus.Scheduled || m.Status == ClientMessageStatus.Held || m.Status == ClientMessageStatus.ToPost)).ToListAsync();
            foreach (var m in waiting.Where(m => AMPay.Domain.Messaging.MessageRules.StoppedByHold(m.Code, hold)))
            {
                m.Status = ClientMessageStatus.Cancelled;
                m.Note = $"Cancelled: collection paused ({hold}).";
            }
        }
        await _db.SaveChangesAsync();
        TempData[hold == CollectionHold.None ? "Success" : "Warning"] = hold == CollectionHold.None
            ? "Collection resumed. Payment messages will go again."
            : $"Collection paused ({hold}). Payment and late-payment messages are stopped; refer this loan to a person.";
        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>An actual collection cost, with its proof. Counts towards the cap on late charges.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.TenantAdministration)]
    public async Task<IActionResult> AddCollectionCost(Guid id, decimal amount, DateTime? chargeDate, string? description, string? proofReference)
    {
        var loan = await _db.Loans.FirstOrDefaultAsync(l => l.Id == id);
        if (loan is null) return NotFound();
        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(loan.TenantId);

        var today = AMPay.Domain.Reporting.Sast.DateOf(DateTime.UtcNow);
        var day = (chargeDate ?? today).Date;
        string? problem = null;
        if (loan.Status != LoanStatus.Disbursed) problem = "Collection costs are for a loan that is being collected.";
        else if (loan.PricingVersion < 2) problem = "Collection costs are kept for loans priced on the new charge rules. This loan was raised before them.";
        else if (amount <= 0 || amount > 100_000) problem = "Enter the amount of the actual cost.";
        else if (string.IsNullOrWhiteSpace(proofReference)) problem = "Enter the invoice number or other proof of the cost.";
        else if (day > today || (loan.DisbursedUtc is { } paid && day < AMPay.Domain.Reporting.Sast.DateOf(paid))) problem = "The date must be between the payout and today.";
        if (problem is not null)
        {
            TempData["Error"] = problem;
            return RedirectToAction(nameof(Details), new { id });
        }

        _db.LoanCharges.Add(new LoanCharge
        {
            TenantId = loan.TenantId, LoanId = loan.Id, Kind = LoanChargeKind.CollectionCost, Amount = Math.Round(amount, 2),
            ChargeDate = day, Description = string.IsNullOrWhiteSpace(description) ? "Collection cost" : description.Trim()[..Math.Min(description.Trim().Length, 300)],
            ProofReference = proofReference!.Trim()[..Math.Min(proofReference.Trim().Length, 100)],
            CreatedByUserId = _users.GetUserId(User)
        });
        await _db.SaveChangesAsync();
        TempData["Success"] = $"Collection cost of R {amount:N2} added. Late charges stop once they reach the cap.";
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<List<LoanCreateModel.PackageOption>> PackagesForAsync
(Guid tenantId) =>
        await _db.CreditPackages.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.IsActive)
            .OrderBy(p => p.Tier).ThenBy(p => p.Name)
            .Select(p => new LoanCreateModel.PackageOption
            {
                Id = p.Id,
                Tier = p.Tier,
                ComingSoon = p.ComingSoon,
                Name = p.Name,
                Description = p.Description,
                MonthlyInterestRate = p.MonthlyInterestRate,
                MonthlyServiceFee = p.MonthlyServiceFee,
                InitiationFeeRate = p.InitiationFeeRate,
                CreditLifeRate = p.CreditLifeRate,
                MinLoanAmount = p.MinLoanAmount,
                MaxLoanAmount = p.MaxLoanAmount,
                MinTermMonths = p.MinTermMonths,
                MaxTermMonths = p.MaxTermMonths
            })
            .ToListAsync();

    /// <summary>
    /// The package for an amount and period: Short Term up to R8 000 over at most 6 months, Long
    /// Term otherwise up to R20 000 over at most 12. The other kinds are coming soon.
    /// </summary>
    private async Task<(CreditPackage? Package, string? Error)> ChoosePackageAsync(Guid tenantId, decimal principal, int instalments)
    {
        var caps = await _caps.ForDateAsync(AMPay.Domain.Reporting.Sast.DateOf(DateTime.UtcNow));
        var choice = PackageChooser.For(principal, instalments, caps);
        if (choice.Tier is null) return (null, choice.Problem);

        var package = await _db.CreditPackages.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.IsActive && !p.ComingSoon && p.Tier == choice.Tier)
            .OrderBy(p => p.Name).FirstOrDefaultAsync();
        return package is null
            ? (null, $"No {PackageChooser.Label(choice.Tier.Value)} package is set up for this lender. An administrator adds it under Credit packages.")
            : (package, null);
    }

    private async Task RepopulateAsync(LoanCreateModel model, Client client)
    {
        model.ClientName = client.FullName;
        model.ClientNumber = client.ClientNumber;
        model.Packages = await PackagesForAsync(client.TenantId);
        model.HasFinancials = HasIncome(client.Financial);
    }

    private static bool HasIncome(ClientFinancial? f) =>
        f?.GrossMonthlyIncome > 0 && f.NetMonthlyIncome > 0;

    /// <summary>
    /// Why this client cannot be lent to, or an empty list when they can.
    /// <para>
    /// Checks the documents directly rather than trusting the status alone. Clients onboarded
    /// before document review existed were moved to Onboarded by a data migration without
    /// any documents on file; the status says they are verified, the documents say they are
    /// not, and the documents win.
    /// </para>
    /// </summary>
    private static List<string> ReasonsCannotBorrow(Client client)
    {
        var reasons = new List<string>();

        if (!ClientStatusInfo.CanBorrow(client.Status))
            reasons.Add($"the client is {ClientStatusInfo.Label(client.Status).ToLowerInvariant()}, not onboarded");

        foreach (var required in DocumentsController.Required)
        {
            var accepted = client.Documents.Any(d =>
                d.DocumentType == required && d.ReviewStatus == DocumentReviewStatus.Approved);

            if (!accepted)
                reasons.Add($"no accepted {DocumentsController.Describe(required).ToLowerInvariant()}");
        }

        return reasons;
    }

    private IActionResult RefuseCannotBorrow(Client client, List<string> reasons)
    {
        TempData["Error"] =
            $"A loan cannot be raised for this client yet: {string.Join("; ", reasons)}. " +
            "The identity document and payslip must both be accepted by a reviewer first.";
        return RedirectToAction("Details", "Clients", new { id = client.Id });
    }

    private IActionResult Refuse(Guid loanId, string message)
    {
        TempData["Error"] = message;
        return RedirectToAction(nameof(Details), new { id = loanId });
    }
}
