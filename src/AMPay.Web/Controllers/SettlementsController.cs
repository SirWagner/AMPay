using AMPay.Domain.Entities;
using AMPay.Domain.Messaging;
using AMPay.Infrastructure.Contracts;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using AMPay.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AMPay.Web.Controllers;

/// <summary>
/// Settlement statements from the lender's side, all from the Settlement card on the loan page.
/// The client reads, accepts and pays through <see cref="SettlementLinkController"/>.
/// </summary>
[Authorize]
public class SettlementsController : Controller
{
    private readonly AppDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly SettlementService _settlements;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MessagingOptions _messaging;

    public SettlementsController(AppDbContext db, ICurrentTenant tenant, SettlementService settlements,
        UserManager<ApplicationUser> users, IOptions<MessagingOptions> messaging)
    {
        _db = db;
        _tenant = tenant;
        _settlements = settlements;
        _users = users;
        _messaging = messaging.Value;
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanCapture)]
    public async Task<IActionResult> Create(Guid loanId, DateTime? settlementDate)
    {
        if (!await CanAccessLoanAsync(loanId)) return NotFound();
        try
        {
            var outcome = await _settlements.IssueAsync(loanId, settlementDate, SettlementRequestedVia.Staff,
                _users.GetUserId(User), PublicBaseUrl());
            if (outcome.Emailed)
                TempData["Success"] = $"Settlement statement {outcome.Quote.Reference} for R {outcome.Quote.SettlementAmount:N2} emailed to {outcome.Quote.Recipient}.";
            else
                TempData["Error"] = $"Statement {outcome.Quote.Reference} is ready but was not emailed: {outcome.Problem} Client link: {outcome.Link}";
        }
        catch (ContractException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return BackToLoan(loanId);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanCapture)]
    public async Task<IActionResult> Resend(Guid id)
    {
        var quote = await _db.SettlementQuotes.AsNoTracking().FirstOrDefaultAsync(q => q.Id == id);
        if (quote is null || !await CanAccessLoanAsync(quote.LoanId)) return NotFound();
        try
        {
            var outcome = await _settlements.ResendAsync(id, PublicBaseUrl());
            if (outcome.Emailed) TempData["Success"] = "Sent again by email with a new link. The earlier link no longer works.";
            else TempData["Error"] = $"Not emailed: {outcome.Problem} Client link: {outcome.Link}";
        }
        catch (ContractException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return BackToLoan(quote.LoanId);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.CanCapture)]
    public async Task<IActionResult> Cancel(Guid id, string? reason)
    {
        var quote = await _db.SettlementQuotes.AsNoTracking().FirstOrDefaultAsync(q => q.Id == id);
        if (quote is null || !await CanAccessLoanAsync(quote.LoanId)) return NotFound();
        try
        {
            await _settlements.CancelAsync(id, reason ?? "");
            TempData["Success"] = $"Settlement statement {quote.Reference} cancelled.";
        }
        catch (ContractException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return BackToLoan(quote.LoanId);
    }

    [HttpGet]
    public async Task<IActionResult> Pdf(Guid id)
    {
        var quote = await _db.SettlementQuotes.AsNoTracking().FirstOrDefaultAsync(q => q.Id == id);
        if (quote is null || !await CanAccessLoanAsync(quote.LoanId)) return NotFound();
        var pdf = await _settlements.RenderPdfAsync(quote, await _settlements.PayLinkAsync(quote, PublicBaseUrl()));
        return File(pdf, "application/pdf", SettlementService.FileNameFor(quote));
    }

    private async Task<bool> CanAccessLoanAsync(Guid loanId)
    {
        var tenantId = await _db.Loans.Where(l => l.Id == loanId).Select(l => (Guid?)l.TenantId).FirstOrDefaultAsync();
        if (tenantId is null) return false;
        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(tenantId.Value);
        return true;
    }

    private IActionResult BackToLoan(Guid loanId) =>
        Redirect(Url.Action("Details", "Loans", new { id = loanId }) + "#settlement");

    private string PublicBaseUrl() =>
        string.IsNullOrWhiteSpace(_messaging.PublicBaseUrl) ? $"{Request.Scheme}://{Request.Host}" : _messaging.PublicBaseUrl;
}
