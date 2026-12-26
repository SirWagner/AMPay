using System.ComponentModel.DataAnnotations;
using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Infrastructure.Contracts;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>
/// Test systems only: creates clients ready for an eMandate - captured, documents accepted,
/// a priced and approved loan, the quote accepted in the branch and the agreement recorded as
/// signed - through the same services a lender uses. Refused while real SMS or email is on.
/// </summary>
[Authorize(Roles = AppRoles.SuperAdmin)]
public class TestRunController : Controller
{
    private readonly AppDbContext _db;
    private readonly IMessageSender _messages;

    public TestRunController(AppDbContext db, IMessageSender messages)
    {
        _db = db;
        _messages = messages;
    }

    public async Task<IActionResult> Index()
    {
        if (!_messages.IsStubbed) return NotFound();
        ViewData["Title"] = "eMandate test run";
        ViewBag.Tenants = await _db.Tenants.AsNoTracking().Where(t => !t.IsPlatformOwner).OrderBy(t => t.Name).ToListAsync();
        ViewBag.Recent = await _db.Loans.AsNoTracking().Include(l => l.Client).Include(l => l.Mandate)
            .Where(l => l.DecisionNotes == "Test run")
            .OrderByDescending(l => l.CreatedUtc).Take(30).ToListAsync();
        return View(new TestRunModel());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(TestRunModel model, [FromServices] ILoanPricingService pricing,
        [FromServices] QuoteService quotes, [FromServices] ContractService contracts)
    {
        if (!_messages.IsStubbed) return NotFound();
        var tenant = await _db.Tenants.FirstOrDefaultAsync(t => t.Id == model.TenantId);
        var package = await _db.CreditPackages.AsNoTracking().Where(p => p.TenantId == model.TenantId && p.IsActive)
            .OrderBy(p => p.Tier).FirstOrDefaultAsync();

        // An existing client: their own details, email, cell and bank account are used.
        Client? existing = null;
        if (!string.IsNullOrWhiteSpace(model.ClientNumber))
        {
            existing = await _db.Clients.Include(c => c.Addresses).Include(c => c.BankAccounts)
                .FirstOrDefaultAsync(c => c.TenantId == model.TenantId && c.ClientNumber == model.ClientNumber.Trim());
            foreach (var key in new[] { nameof(model.Email), nameof(model.Cell), nameof(model.AccountHolder), nameof(model.BankName), nameof(model.BranchCode), nameof(model.AccountNumber) })
                ModelState.Remove(key);
        }

        var problem = tenant is null ? "Choose a business."
            : model.ClientNumber is { Length: > 0 } && existing is null ? $"No client {model.ClientNumber} at this business."
            : existing is not null && existing.BankAccounts.Count == 0 ? "That client has no bank account captured."
            : existing is null && new[] { model.Email, model.Cell, model.AccountHolder, model.BankName, model.BranchCode, model.AccountNumber }.Any(string.IsNullOrWhiteSpace)
                ? "Fill in the email, cell and bank account for the new test clients, or give an existing client number."
            : string.IsNullOrWhiteSpace(tenant.NcrNumber) ? "The business needs its NCR number before a quote can be issued."
            : package is null ? "The business has no active credit package."
            : !ModelState.IsValid ? "Check the fields."
            : null;
        if (problem is not null)
        {
            TempData["Error"] = problem;
            return RedirectToAction(nameof(Index));
        }

        var user = User.Identity?.Name;
        var today = AMPay.Domain.Reporting.Sast.DateOf(DateTime.UtcNow);
        var stamp = DateTime.UtcNow.ToString("MMddHHmm");
        var made = new List<string>();
        var rnd = Random.Shared;

        for (var i = 1; i <= model.Count; i++)
        {
            var client = existing ?? NewTestClient(model, tenant!.Id, stamp, i, user);
            if (existing is null) _db.Clients.Add(client);

            var quote = pricing.Quote(new LoanQuoteRequest(1_000m + 500m * (i - 1), 3, LoanOrigination.DefaultFirstCollectionDate(25, today)), package!);
            var highest = await _db.Loans.AsNoTracking()
                .Where(l => l.TenantId == tenant.Id && l.LoanNumber.StartsWith(LoanOrigination.LoanNumberPrefix))
                .OrderByDescending(l => l.LoanNumber).Select(l => l.LoanNumber).FirstOrDefaultAsync();
            var loan = new Loan
            {
                TenantId = tenant.Id, ClientId = client.Id, CreditPackageId = package!.Id,
                LoanNumber = LoanOrigination.NextLoanNumber(highest), Status = LoanStatus.Approved,
                CreatedByUserId = user, DecidedUtc = DateTime.UtcNow, DecidedByUserId = user,
                DecisionNotes = "Test run", AgreementDate = today
            };
            var schedule = LoanOrigination.ApplyQuote(loan, quote);
            _db.Loans.Add(loan);
            _db.LoanScheduleEntries.AddRange(schedule);
            await _db.SaveChangesAsync();

            try
            {
                var q = await quotes.IssueAsync(loan.Id, user);
                await quotes.RecordInBranchAsync(q.Id, new[] { 0, 1, 2 }, user);
                var c = await contracts.IssueAsync(loan.Id, user);
                using var pdf = new MemoryStream(contracts.RenderPdf(c));
                await contracts.RecordSignedCopyAsync(c.Id, pdf, $"{c.Reference.Replace('/', '-')}-signed.pdf", "application/pdf", user);
                made.Add(loan.LoanNumber);
            }
            catch (ContractException ex)
            {
                made.Add($"{loan.LoanNumber} (stopped: {ex.Message})");
            }
        }

        TempData["Success"] = $"Created {model.Count} test loan(s) under {tenant!.Name}{(existing is null ? "" : $" for {existing.FirstName} {existing.Surname}")}: {string.Join(", ", made)}. Send each one's eMandate from the list below.";
        return RedirectToAction(nameof(Index));
    }

    private static Client NewTestClient(TestRunModel model, Guid tenantId, string stamp, int i, string? user)
    {
        var dob = new DateTime(1975, 1, 1).AddDays(Random.Shared.Next(0, 365 * 25));
        var client = new Client
        {
            TenantId = tenantId, ClientNumber = $"T{stamp}{i}", Title = "Mr",
            FirstName = "Test", Surname = $"eMandate {stamp}-{i}",
            IdNumber = FictionalSaId(dob), IsSaIdNumber = true, DateOfBirth = dob, Gender = "Male",
            Status = ClientStatus.Active, CreatedByUserId = user,
            Financial = new ClientFinancial { GrossMonthlyIncome = 30_000m, NetMonthlyIncome = 24_000m, TotalMonthlyExpenses = 8_000m, TotalMonthlyDebtRepayments = 0m },
            Employment = new ClientEmployment { EmployerName = "Test Employer (Pty) Ltd", Occupation = "Tester", SalaryDay = 25, EmploymentType = "Permanent" },
            OtherDetails = new ClientOtherDetails { DataProcessingConsent = true, DataProcessingConsentUtc = DateTime.UtcNow }
        };
        client.Addresses.Add(new ClientAddress
        {
            AddressType = AddressType.Physical, Line1 = $"{i} Test Street", Suburb = "Sandton", City = "Johannesburg",
            Province = "Gauteng", PostalCode = "2196", MobileNumber = model.Cell.Trim(), EmailAddress = model.Email.Trim()
        });
        client.BankAccounts.Add(new ClientBankAccount
        {
            AccountHolderName = model.AccountHolder.Trim(), BankName = model.BankName.Trim(), BranchCode = model.BranchCode.Trim(),
            AccountNumber = model.AccountNumber.Trim(), AccountType = model.AccountType, IsPrimary = true
        });
        foreach (var type in new[] { DocumentType.IdDocument, DocumentType.Payslip })
            client.Documents.Add(new ClientDocument { DocumentType = type, FileName = $"test-{type}.pdf", StoragePath = "test/not-stored", SizeBytes = 1, ReviewStatus = DocumentReviewStatus.Approved });
        return client;
    }

    /// <summary>A fictional SA ID with a valid check digit.</summary>
    private static string FictionalSaId(DateTime dob)
    {
        var body = $"{dob:yyMMdd}{Random.Shared.Next(0, 5000):D4}08";
        var sum = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var d = body[body.Length - 1 - i] - '0';
            if (i % 2 == 0) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return body + ((10 - sum % 10) % 10);
    }
}

public class TestRunModel
{
    [Required] public Guid TenantId { get; set; }
    [Range(1, 5)] public int Count { get; set; } = 3;

    /// <summary>An existing client's number: give them the test loans instead of creating test clients.</summary>
    [Display(Name = "Existing client number (optional)")] public string? ClientNumber { get; set; }
    [EmailAddress, Display(Name = "Email for every test client (the signing PIN goes here)")] public string Email { get; set; } = "";
    [Display(Name = "Cell number for every test client")] public string Cell { get; set; } = "";
    [Display(Name = "Account holder")] public string AccountHolder { get; set; } = "";
    [Display(Name = "Bank")] public string BankName { get; set; } = "";
    [Display(Name = "Branch code")] public string BranchCode { get; set; } = "";
    [Display(Name = "Account number")] public string AccountNumber { get; set; } = "";
    [Display(Name = "Account type")] public BankAccountType AccountType { get; set; } = BankAccountType.Cheque;
}
