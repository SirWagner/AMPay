using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Netcash;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using AMPay.Infrastructure.Netcash;
using AMPay.Web.Models;
using AMPay.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>
/// DebiCheck mandate origination.
/// <para>
/// The two routes differ in more than a flag. TT1 answers inside the request, so the operator
/// finds out immediately. TT2 needs the masterfile entry to exist at Netcash first, then goes
/// up in a batch, and the bank answers later on a postback - so the mandate sits in
/// SubmittedToBank and the operator must not be told it succeeded.
/// </para>
/// </summary>
[Authorize(Policy = AppPolicies.CanCapture)]
public class MandatesController : Controller
{
    private readonly AppDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly INetcashDebiCheckService _debiCheck;
    private readonly INetcashDebitOrderService _debitOrders;
    private readonly INetcashSecretStore _secrets;
    private readonly INetcashCapabilityService _capabilities;
    private readonly ILogger<MandatesController> _log;

    public MandatesController(
        AppDbContext db,
        ICurrentTenant tenant,
        INetcashDebiCheckService debiCheck,
        INetcashDebitOrderService debitOrders,
        INetcashSecretStore secrets,
        INetcashCapabilityService capabilities,
        ILogger<MandatesController> log)
    {
        _db = db;
        _tenant = tenant;
        _debiCheck = debiCheck;
        _debitOrders = debitOrders;
        _secrets = secrets;
        _capabilities = capabilities;
        _log = log;
    }

    public async Task<IActionResult> Index(MandateStatus? status)
    {
        ViewData["Title"] = "DebiCheck mandates";
        await _tenant.LoadAsync();

        var query = _db.Mandates.AsNoTracking().Include(m => m.Client).AsQueryable();

        if (_tenant.TenantId is not null)
            query = query.Where(m => m.TenantId == _tenant.TenantId);
        else if (!_tenant.IsPlatformUser)
            return RedirectToAction("Index", "Tenants");

        if (status is not null) query = query.Where(m => m.Status == status);
        ViewBag.Status = status;

        var mandates = await query.OrderByDescending(m => m.CreatedUtc).Take(200).ToListAsync();
        return View(mandates);
    }

    [HttpGet]
    public async Task<IActionResult> Create(Guid clientId, Guid? loanId)
    {
        ViewData["Title"] = "New DebiCheck mandate";

        var client = await _db.Clients
            .Include(c => c.BankAccounts)
            .Include(c => c.Payback)
            .Include(c => c.Addresses)
            .FirstOrDefaultAsync(c => c.Id == clientId);

        if (client is null) return NotFound();

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(client.TenantId);

        // A mandate always collects one loan's signed agreement.
        if (loanId is null)
        {
            var waiting = await AMPay.Web.Services.MandateGate.WaitingAsync(_db, client.Id);
            loanId = waiting.FirstOrDefault(g => g.Ready)?.LoanId;
            if (loanId is null)
            {
                TempData["Error"] = waiting.FirstOrDefault()?.Problem
                    ?? "This client has no approved loan waiting for a debit mandate.";
                return RedirectToAction("Details", "Clients", new { id = clientId });
            }
        }

        if (client.BankAccounts.Count == 0)
        {
            TempData["Error"] = "Capture a bank account before creating a mandate.";
            return RedirectToAction("Banking", "Clients", new { id = clientId });
        }

        // Tell the operator before they fill in a form, not after they submit it.
        var capability = await _capabilities.GetAsync(client.TenantId, NetcashServiceId.DebitOrders);
        ViewBag.Capability = capability;

        var templates = capability.IsUsable
            ? await _debiCheck.RetrieveMandateTemplatesAsync(capability.ServiceKey!)
            : NetcashResult<IReadOnlyList<string>>.Ok(Array.Empty<string>());

        var model = new CreateMandateModel
        {
            ClientId = client.Id,
            ClientName = $"{client.FirstName} {client.Surname}".Trim(),
            ClientNumber = client.ClientNumber,
            AccountReference = AMPay.Domain.Portal.NetcashReference.Clean(client.ClientNumber),
            CollectionAmount = client.Payback?.InstalmentAmount ?? 0m,
            Frequency = client.Payback?.Frequency ?? DebitFrequency.Monthly,
            CollectionDayCode = client.Payback?.CollectionDayCode,
            FirstCollectionDate = client.Payback?.FirstCollectionDate,
            FirstCollectionDiffers = client.Payback?.FirstCollectionDiffers ?? false,
            FirstCollectionAmount = client.Payback?.FirstCollectionAmount,
            TrackingDays = client.Payback?.TrackingDays ?? 5,
            BankAccountId = client.BankAccounts.FirstOrDefault(a => a.IsPrimary)?.Id
                            ?? client.BankAccounts.First().Id,
            AvailableTemplates = templates.Data?.ToList() ?? new List<string>(),
            BankAccounts = client.BankAccounts.Select(a => new CreateMandateModel.BankAccountOption
            {
                Id = a.Id,
                Label = $"{a.BankName} {a.MaskedAccountNumber} ({a.AccountType})"
            }).ToList()
        };

        model.MandateTemplateId = model.AvailableTemplates.FirstOrDefault();

        // Originated from a loan: the loan is the source of truth for what is collected,
        // so its figures replace anything left over on the legacy payback tab.
        if (loanId is not null)
        {
            var (loan, problem) = await LoanForMandateAsync(loanId.Value, client.Id);
            if (loan is null)
            {
                TempData["Error"] = problem;
                return RedirectToAction("Details", "Loans", new { id = loanId });
            }

            model.LoanId = loan.Id;
            model.LoanNumber = loan.LoanNumber;

            // The signed eMandate's reference and account: Netcash already holds them on the
            // debit order masterfile, which DebiCheck needs.
            var eMandate = await _db.Mandates.AsNoTracking().FirstAsync(m => m.Id == loan.MandateId);
            model.AccountReference = eMandate.AccountReference;
            if (eMandate.BankAccountId is { } bankAccountId && client.BankAccounts.Any(a => a.Id == bankAccountId))
                model.BankAccountId = bankAccountId;

            // The first instalment is the largest, because credit life falls with the
            // balance - so it is the ceiling the mandate must allow.
            model.CollectionAmount = loan.FirstInstalment;
            model.Frequency = loan.Frequency;
            model.CollectionDayCode = loan.CollectionDayCode;
            model.FirstCollectionDate = loan.FirstCollectionDate;
            model.FirstCollectionDiffers = false;
            model.FirstCollectionAmount = null;
            model.TrackingDays = loan.TrackingDays;
        }

        return View(model);
    }

    /// <summary>
    /// The loan a mandate may be raised for: same client, approved or disbursed, and not
    /// already carrying one, with the quote accepted and the agreement signed. Returns the reason when it cannot be used.
    /// </summary>
    private async Task<(Loan? Loan, string? Problem)> LoanForMandateAsync(Guid loanId, Guid clientId)
    {
        var loan = await _db.Loans.FirstOrDefaultAsync(l => l.Id == loanId);

        if (loan is null || loan.ClientId != clientId)
            return (null, "That loan does not belong to this client.");

        _tenant.EnsureCanAccess(loan.TenantId);

        if (await AMPay.Web.Services.MandateGate.DebiCheckProblemAsync(_db, loan) is { } blocked)
            return (null, blocked);

        return (loan, null);
    }

    /// <summary>States from which a mandate will never collect.</summary>
    public static bool IsDeadMandate(MandateStatus status) =>
        status is MandateStatus.Failed or MandateStatus.Rejected
            or MandateStatus.Cancelled or MandateStatus.Expired;

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateMandateModel model)
    {
        ViewData["Title"] = "New DebiCheck mandate";

        var client = await _db.Clients
            .Include(c => c.BankAccounts)
            .Include(c => c.Addresses)
            .FirstOrDefaultAsync(c => c.Id == model.ClientId);

        if (client is null) return NotFound();

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(client.TenantId);

        var account = client.BankAccounts.FirstOrDefault(a => a.Id == model.BankAccountId);
        if (account is null)
            ModelState.AddModelError(nameof(model.BankAccountId), "Choose a bank account.");

        var mobile = client.Addresses
            .Select(a => a.MobileNumber)
            .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m));

        if (string.IsNullOrWhiteSpace(mobile))
            ModelState.AddModelError(string.Empty,
                "This client has no mobile number. DebiCheck cannot authenticate without one.");

        if (model.MandateType == MandateType.DebiCheckTt1RealTime
            && string.IsNullOrWhiteSpace(model.MandateTemplateId))
            ModelState.AddModelError(nameof(model.MandateTemplateId),
                "Real-time TT1 requires a mandate template configured for real-time use.");

        if (model.FirstCollectionDiffers && model.FirstCollectionAmount is null)
            ModelState.AddModelError(nameof(model.FirstCollectionAmount),
                "Enter the first collection amount.");

        // Re-checked on post: the loan could have been cancelled, or given a mandate by a
        // colleague, while this form sat open.
        Loan? loan = null;
        if (model.LoanId is not null)
        {
            (loan, var problem) = await LoanForMandateAsync(model.LoanId.Value, client.Id);
            if (loan is null) ModelState.AddModelError(string.Empty, problem!);
        }
        else
        {
            ModelState.AddModelError(string.Empty,
                "Originate the mandate from its loan, once the client has accepted the quote and signed the agreement.");
        }

        if (!ModelState.IsValid)
        {
            await RepopulateAsync(model, client);
            return View(model);
        }

        var capability = await _capabilities.GetAsync(client.TenantId, NetcashServiceId.DebitOrders);
        if (!capability.IsUsable)
        {
            // Nothing is written. The mandate is not created in a half-state that an operator
            // would later have to reconcile against a Netcash account that never heard of it.
            _log.LogWarning("Mandate blocked for tenant {TenantId}: {State} - {Message}",
                client.TenantId, capability.State, capability.Message);

            ViewBag.Capability = capability;
            ModelState.AddModelError(string.Empty,
                capability.Message + (capability.Remedy is null ? "" : " " + capability.Remedy));

            await RepopulateAsync(model, client);
            return View(model);
        }

        var serviceKey = capability.ServiceKey!;

        var mandate = new DebiCheckMandate
        {
            TenantId = client.TenantId,
            ClientId = client.Id,
            BankAccountId = account!.Id,
            MandateType = model.MandateType,
            AccountReference = AMPay.Domain.Portal.NetcashReference.Clean(model.AccountReference),
            MandateTemplateId = model.MandateTemplateId,
            CollectionAmount = model.CollectionAmount,
            FirstCollectionDiffers = model.FirstCollectionDiffers,
            FirstCollectionAmount = model.FirstCollectionDiffers ? model.FirstCollectionAmount : null,
            FirstCollectionDate = model.FirstCollectionDate,
            Frequency = model.Frequency,
            CollectionDayCode = model.CollectionDayCode,
            TrackingDays = model.TrackingDays,
            Status = MandateStatus.Draft,
            CreatedByUserId = User.Identity?.Name
        };

        _db.Mandates.Add(mandate);

        // The loan keeps collecting by its signed eMandate; it moves to this DebiCheck only once
        // the bank approves it (MandateGate.LinkDebiCheckAsync), matched on the account reference.
        await _db.SaveChangesAsync();

        var request = new DebiCheckAuthenticateRequest
        {
            AccountReference = mandate.AccountReference,
            MandateTemplateId = mandate.MandateTemplateId ?? string.Empty,
            IsIdNumber = client.IsSaIdNumber,
            DebtorIdentification = client.IdNumber,
            AccountName = $"{client.FirstName} {client.Surname}".Trim(),
            BankAccountName = account.AccountHolderName,
            BranchCode = account.BranchCode,
            BankAccountNumber = account.AccountNumber,
            BankAccountType = account.AccountType,
            MobileNumber = mobile!,
            EmailAddress = client.Addresses.Select(a => a.EmailAddress)
                .FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)),
            CollectionAmount = mandate.CollectionAmount,
            FirstCollectionDiffers = mandate.FirstCollectionDiffers,
            FirstCollectionAmount = mandate.FirstCollectionAmount,
            FirstCollectionDate = mandate.FirstCollectionDate,
            CollectionDayCode = mandate.CollectionDayCode
        };

        if (mandate.MandateType == MandateType.DebiCheckTt1RealTime)
            await SubmitRealTimeAsync(mandate, request, serviceKey);
        else
            await SubmitBatchAsync(mandate, request, serviceKey, client);

        await _db.SaveChangesAsync();

        return RedirectToAction(nameof(Details), new { id = mandate.Id });
    }

    /// <summary>TT1: the bank answers inside this call.</summary>
    private async Task SubmitRealTimeAsync(
        DebiCheckMandate mandate, DebiCheckAuthenticateRequest request, string serviceKey)
    {
        // Netcash only authenticates an account it already holds on the debit order masterfile
        // ("Account reference invalid" otherwise), so the entry goes up first and is loaded before TT1.
        var onMasterfile = await _db.Mandates.AnyAsync(e => e.TenantId == mandate.TenantId && e.MandateType == MandateType.NetcashEMandate &&
                                                           e.Status == MandateStatus.Authenticated && e.AccountReference == mandate.AccountReference);
        if (!onMasterfile && !await AddToMasterfileAsync(mandate, request, serviceKey)) return;
        if (onMasterfile)
            AddEvent(mandate, "OnMasterfile", MandateStatus.Draft, MandateStatus.Draft, "Already on the Netcash masterfile from the signed eMandate.");

        mandate.SubmittedUtc = DateTime.UtcNow;
        AddEvent(mandate, "Submitted", MandateStatus.Draft, MandateStatus.SubmittedToBank,
            "TT1 real-time authentication submitted.");
        await SendRealTimeAsync(mandate, request, serviceKey);
    }

    /// <summary>Puts the account on Netcash's debit order masterfile and waits for it to load. False when it did not.</summary>
    private async Task<bool> AddToMasterfileAsync(DebiCheckMandate mandate, DebiCheckAuthenticateRequest request, string serviceKey)
    {
        var actionDate = mandate.FirstCollectionDate ?? DateTime.UtcNow.Date.AddDays(2);
        var masterfile = await MasterfileAsync(mandate, request, serviceKey, actionDate);
        var upload = await _debitOrders.UploadMasterfileAsync(serviceKey, masterfile);
        if (!upload.Success || string.IsNullOrEmpty(upload.Data))
        {
            mandate.Status = MandateStatus.Failed;
            mandate.ErrorCode = upload.Code;
            mandate.ResponseMessage = upload.Message;
            AddEvent(mandate, "MasterfileFailed", MandateStatus.Draft, MandateStatus.Failed, upload.Message ?? "Masterfile upload failed.");
            TempData["Error"] = $"The client could not be added to the Netcash masterfile, so the mandate was not sent. {upload.Message}";
            return false;
        }

        string? refused = null;
        var loaded = false;
        for (var i = 0; i < 24 && !loaded; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            var report = await _debitOrders.GetLoadReportAsync(serviceKey, upload.Data);
            if (!report.Success || report.Data is null) continue;
            loaded = true;
            var parsed = AMPay.Infrastructure.Netcash.CollectionFile.ParseLoadReport(report.Data);
            if (parsed.Result.Equals("UNSUCCESSFUL", StringComparison.OrdinalIgnoreCase) || parsed.Errors.Count > 0)
                refused = string.Join("; ", parsed.Errors.Select(e => e.Message).DefaultIfEmpty(parsed.Result));
        }
        if (refused is not null || !loaded)
        {
            mandate.Status = MandateStatus.Failed;
            mandate.ResponseMessage = refused ?? "Netcash had not loaded the masterfile entry after two minutes. Try again shortly.";
            AddEvent(mandate, "MasterfileFailed", MandateStatus.Draft, MandateStatus.Failed, mandate.ResponseMessage);
            TempData["Error"] = "The client was not added to the Netcash masterfile, so the mandate was not sent: " + mandate.ResponseMessage;
            return false;
        }
        AddEvent(mandate, "MasterfileUploaded", MandateStatus.Draft, MandateStatus.Draft, $"Added to the Netcash masterfile (file {upload.Data}).");
        return true;
    }

    private async Task SendRealTimeAsync(DebiCheckMandate mandate, DebiCheckAuthenticateRequest request, string serviceKey)
    {

        var result = await _debiCheck.AuthenticateRealTimeAsync(serviceKey, request);
        // Not answered in the call: keep asking Netcash for a while, in case the postback never comes.
        HttpContext.RequestServices.GetRequiredService<AMPay.Web.Services.EMandateWatcher>().Watch(mandate.TenantId);

        mandate.ErrorCode = result.Code;
        mandate.ResponseMessage = result.Message;

        if (result.Code == NetcashCodes.NoAnswer)
        {
            mandate.Status = MandateStatus.AwaitingDebtorAuthentication;
            AddEvent(mandate, "NoAnswerYet", MandateStatus.SubmittedToBank, MandateStatus.AwaitingDebtorAuthentication,
                "Sent to the bank; Netcash closed the call before the client answered. AM-Pay keeps checking.");
            TempData["Info"] = "Sent to the client's bank. They approve it in their banking app; AM-Pay checks with Netcash and updates this page. Use Check with Netcash to look now.";
            return;
        }

        if (!result.Success || result.Data is null)
        {
            mandate.Status = MandateStatus.Failed;
            AddEvent(mandate, "Failed", MandateStatus.SubmittedToBank, MandateStatus.Failed,
                result.Message ?? "TT1 submission failed.");

            TempData["Error"] = result.Message ?? "The mandate could not be submitted.";
            return;
        }

        var data = result.Data;
        mandate.ContractReference = data.ContractReference;
        mandate.BankResponseCode = data.BankResponseCode;
        mandate.BankservResponseCode = data.BankservResponseCode;
        mandate.ClientResponseCode = data.ClientResponseCode;

        if (data.IsAccepted)
        {
            mandate.Status = MandateStatus.Authenticated;
            mandate.AuthenticatedUtc = DateTime.UtcNow;
            AddEvent(mandate, "Authenticated", MandateStatus.SubmittedToBank, MandateStatus.Authenticated,
                $"Accepted by the bank. Contract reference {data.ContractReference}.");
            var moved = await AMPay.Web.Services.MandateGate.LinkDebiCheckAsync(_db, mandate);

            TempData["Success"] = moved is null
                ? "The client's bank approved the DebiCheck mandate."
                : $"The client's bank approved the DebiCheck mandate. {moved.LoanNumber} is now collected by DebiCheck instead of the eMandate.";
        }
        else
        {
            mandate.Status = MandateStatus.Rejected;
            AddEvent(mandate, "Rejected", MandateStatus.SubmittedToBank, MandateStatus.Rejected,
                $"Bank response {data.BankResponseCode}, Bankserv {data.BankservResponseCode}.");

            TempData["Error"] = "The debtor bank rejected this mandate.";
        }
    }

    /// <summary>The debit order masterfile entry for the mandate's account (Netcash's "Update" file).</summary>
    private async Task<string> MasterfileAsync(DebiCheckMandate mandate, DebiCheckAuthenticateRequest request, string serviceKey, DateTime actionDate) =>
        new NifFileBuilder(serviceKey, await _secrets.GetSoftwareVendorKeyAsync(), NifInstruction.Update, $"MF-{mandate.AccountReference}", actionDate)
            .WithAmountField(NifField.DefaultDebitAmount)
            .AddTransaction(t => t
                .Set(NifField.AccountReference, request.AccountReference)
                .Set(NifField.AccountName, request.AccountName)
                .Set(NifField.BankingDetailType, (int)BankingDetailType.BankAccount)
                .Set(NifField.BankAccountName, request.BankAccountName)
                .Set(NifField.BankAccountType, (int)request.BankAccountType)
                .Set(NifField.BranchCode, request.BranchCode)
                .Set(NifField.Filler, string.Empty)
                .Set(NifField.AccountNumber, request.BankAccountNumber)
                .SetAmount(NifField.DefaultDebitAmount, request.CollectionAmount)
                .SetAmount(NifField.Amount, request.CollectionAmount))
            .Build();

    /// <summary>
    /// TT2: masterfile first, then the authentication batch. The outcome arrives later on
    /// the NetConnector postback, so the mandate is left waiting rather than marked good.
    /// </summary>
    private async Task SubmitBatchAsync(
        DebiCheckMandate mandate,
        DebiCheckAuthenticateRequest request,
        string serviceKey,
        Client client)
    {
        mandate.Status = MandateStatus.PendingMasterfile;

        var actionDate = mandate.FirstCollectionDate ?? DateTime.UtcNow.Date.AddDays(2);

        // Step one: the masterfile entry. Netcash rejects a DebiCheckAuthentication
        // instruction for an account it does not already hold.
        var masterfile = await MasterfileAsync(mandate, request, serviceKey, actionDate);

        var masterfileResult = await _debitOrders.UploadMasterfileAsync(serviceKey, masterfile);

        if (!masterfileResult.Success)
        {
            mandate.Status = MandateStatus.Failed;
            mandate.ErrorCode = masterfileResult.Code;
            mandate.ResponseMessage = masterfileResult.Message;

            AddEvent(mandate, "MasterfileFailed", MandateStatus.PendingMasterfile, MandateStatus.Failed,
                masterfileResult.Message ?? "Masterfile upload failed.");

            TempData["Error"] =
                $"The masterfile upload failed, so the mandate was not submitted. {masterfileResult.Message}";
            return;
        }

        AddEvent(mandate, "MasterfileUploaded", MandateStatus.PendingMasterfile, MandateStatus.PendingMasterfile,
            $"Masterfile batch accepted, file token {masterfileResult.Data}.");

        // Step two: the authentication request itself.
        var batchResult = await _debiCheck.AuthenticateBatchAsync(
            serviceKey, new[] { request }, actionDate, $"DC-{mandate.AccountReference}");

        mandate.ErrorCode = batchResult.Code;
        mandate.ResponseMessage = batchResult.Message;

        if (!batchResult.Success)
        {
            mandate.Status = MandateStatus.Failed;
            AddEvent(mandate, "Failed", MandateStatus.PendingMasterfile, MandateStatus.Failed,
                batchResult.Message ?? "Batch authentication failed.");

            TempData["Error"] = batchResult.Message ?? "The mandate batch was rejected.";
            return;
        }

        mandate.FileToken = batchResult.Data;
        mandate.SubmittedUtc = DateTime.UtcNow;
        mandate.Status = MandateStatus.SubmittedToBank;

        AddEvent(mandate, "Submitted", MandateStatus.PendingMasterfile, MandateStatus.SubmittedToBank,
            $"Authentication batch accepted, file token {batchResult.Data}. Awaiting the bank postback.");

        TempData["Info"] =
            "The mandate has been submitted for batch authentication. " +
            "A file token is not an approval - the bank result arrives on the NetConnector postback.";
    }

    [HttpGet]
    public async Task<IActionResult> Details(Guid id)
    {
        ViewData["Title"] = "Mandate";

        var mandate = await _db.Mandates
            .Include(m => m.Client)
            .Include(m => m.BankAccount)
            .Include(m => m.Events)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (mandate is null) return NotFound();

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(mandate.TenantId);

        return View(mandate);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(Guid id, string reasonCode)
    {
        var mandate = await _db.Mandates.FirstOrDefaultAsync(m => m.Id == id);
        if (mandate is null) return NotFound();

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(mandate.TenantId);

        if (string.IsNullOrWhiteSpace(mandate.ContractReference))
        {
            // Nothing reached the bank, so there is nothing at Netcash to cancel.
            var from = mandate.Status;
            mandate.Status = MandateStatus.Cancelled;
            mandate.CancelledUtc = DateTime.UtcNow;
            AddEvent(mandate, "Cancelled", from, MandateStatus.Cancelled, "Cancelled locally before submission.");
            await _db.SaveChangesAsync();

            TempData["Success"] = "Mandate cancelled.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var capability = await _capabilities.GetAsync(mandate.TenantId, NetcashServiceId.DebitOrders);
        if (!capability.IsUsable)
        {
            // The mandate stays as it is. Marking it cancelled locally while Netcash still
            // holds a live authority would leave the two systems disagreeing about whether
            // this debtor can be collected from.
            TempData["Error"] = capability.Message +
                (capability.Remedy is null ? "" : " " + capability.Remedy);

            return RedirectToAction(nameof(Details), new { id });
        }

        var serviceKey = capability.ServiceKey!;

        var result = await _debiCheck.CancelAuthenticationAsync(
            serviceKey, mandate.ContractReference, reasonCode ?? "01");

        if (result.Success)
        {
            var from = mandate.Status;
            mandate.Status = MandateStatus.Cancelled;
            mandate.CancelledUtc = DateTime.UtcNow;
            AddEvent(mandate, "Cancelled", from, MandateStatus.Cancelled,
                $"Cancellation sent to Netcash, reason {reasonCode}.");

            TempData["Success"] = "Cancellation submitted.";
        }
        else
        {
            TempData["Error"] = result.Message ?? "The cancellation was rejected.";
        }

        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Details), new { id });
    }

    // ------------------------------------------------------------- helpers

    private void AddEvent(
        DebiCheckMandate mandate, string type, MandateStatus? from, MandateStatus? to, string detail)
    {
        // Registered on the DbSet rather than on mandate.Events: these entities set their own
        // Guid key, so attaching through a tracked parent's navigation makes EF treat the row
        // as pre-existing and emit an UPDATE instead of an INSERT.
        _db.MandateEvents.Add(new MandateEvent
        {
            MandateId = mandate.Id,
            EventType = type,
            FromStatus = from,
            ToStatus = to,
            Detail = detail,
            UserId = User.Identity?.Name
        });

        _log.LogInformation("Mandate {Reference}: {Type} - {Detail}",
            mandate.AccountReference, type, detail);
    }

    /// <summary>
    /// Resolves the debit order key through the capability service, which is the only thing
    /// allowed to decide whether a key is usable. It returns null rather than a placeholder
    /// when stubs are off and the key is missing, so a configuration gap can never be sent to
    /// Netcash as a bad credential.
    /// </summary>
    private async Task<string?> ResolveDebitOrderKeyAsync(Guid tenantId)
    {
        var capability = await _capabilities.GetAsync(tenantId, NetcashServiceId.DebitOrders);
        return capability.IsUsable ? capability.ServiceKey : null;
    }

    private async Task RepopulateAsync(CreateMandateModel model, Client client)
    {
        model.ClientName = $"{client.FirstName} {client.Surname}".Trim();
        model.ClientNumber = client.ClientNumber;
        model.BankAccounts = client.BankAccounts.Select(a => new CreateMandateModel.BankAccountOption
        {
            Id = a.Id,
            Label = $"{a.BankName} {a.MaskedAccountNumber} ({a.AccountType})"
        }).ToList();

        var key = await ResolveDebitOrderKeyAsync(client.TenantId);

        var templates = key is null
            ? NetcashResult<IReadOnlyList<string>>.Ok(Array.Empty<string>())
            : await _debiCheck.RetrieveMandateTemplatesAsync(key);

        model.AvailableTemplates = templates.Data?.ToList() ?? new List<string>();
    }
}
