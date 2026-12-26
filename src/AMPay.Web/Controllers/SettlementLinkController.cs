using AMPay.Domain.Entities;
using AMPay.Domain.Messaging;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Contracts;
using AMPay.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AMPay.Web.Controllers;

/// <summary>
/// The client's side of a settlement statement. <c>/s/{token}</c> is the emailed link: read it,
/// accept it online (ID number and name), pay by Pay Now, download the PDF. <c>/settle/{key}</c>
/// is the self-service button: the client picks a date and the statement is issued at once.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting(RateLimits.PublicPages)]
public class SettlementLinkController : Controller
{
    private readonly AppDbContext _db;
    private readonly SettlementService _settlements;
    private readonly MessagingOptions _messaging;
    private readonly string? _secret;

    public SettlementLinkController(AppDbContext db, SettlementService settlements,
        IOptions<MessagingOptions> messaging, IOptions<Services.PortalOptions> portal)
    {
        _db = db;
        _settlements = settlements;
        _messaging = messaging.Value;
        _secret = portal.Value.ApiKey;
    }

    /// <summary>
    /// The self-service key for a loan: the loan id and an HMAC of it under the portal's shared
    /// key. Stable, so the client's portal page does not change on every sync; only that page carries it.
    /// </summary>
    public static string KeyFor(string secret, Guid loanId) => $"{loanId:N}-{Mac(secret, loanId)}";

    private static string Mac(string secret, Guid loanId)
    {
        var mac = System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(secret), System.Text.Encoding.UTF8.GetBytes($"settle:{loanId:N}"));
        return Convert.ToBase64String(mac, 0, 18).Replace('+', '-').Replace('/', '_');
    }

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        base.OnActionExecuting(context);
    }

    // ------------------------------------------------------------ the emailed link

    [HttpGet("s/{token}")]
    public async Task<IActionResult> Index(string token)
    {
        var quote = await _settlements.FindByTokenAsync(token);
        if (quote is null) return Gone();
        return View("Index", await PageAsync(token, quote));
    }

    [HttpPost("s/{token}/accept")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Accept(string token, string? fullName, string? idNumber, bool accepted = false)
    {
        var quote = await _settlements.FindByTokenAsync(token);
        if (quote is null) return Gone();
        try
        {
            await _settlements.AcceptOnlineAsync(quote, fullName, idNumber, accepted,
                HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Headers.UserAgent.ToString());
            TempData["SettleNotice"] = "Thank you - you accepted the settlement statement. A copy has been emailed to you. Pay below to close your loan.";
        }
        catch (ContractException ex)
        {
            TempData["SettleError"] = ex.Message;
        }
        return Redirect($"/s/{Uri.EscapeDataString(token)}#accept");
    }

    [HttpGet("s/{token}/statement.pdf")]
    public async Task<IActionResult> Pdf(string token)
    {
        var quote = await _settlements.FindByTokenAsync(token);
        if (quote is null) return Gone();
        var pdf = await _settlements.RenderPdfAsync(quote, await _settlements.PayLinkAsync(quote, PublicBaseUrl()));
        return File(pdf, "application/pdf", SettlementService.FileNameFor(quote));
    }

    [HttpGet("s/{token}/pay")]
    public async Task<IActionResult> Pay(string token)
    {
        var quote = await _settlements.FindByTokenAsync(token);
        if (quote is null) return Gone();
        if (!quote.IsOpenOn(Sast.DateOf(DateTime.UtcNow))) return Redirect($"/s/{Uri.EscapeDataString(token)}");
        var link = await _settlements.PayLinkAsync(quote, PublicBaseUrl());
        return link is null ? Redirect($"/s/{Uri.EscapeDataString(token)}") : Redirect(link);
    }

    // ------------------------------------------------------------ self-service request

    [HttpGet("settle/{key}")]
    public async Task<IActionResult> RequestForm(string key)
    {
        var loan = await LoanForKeyAsync(key);
        if (loan is null) return Gone();
        return View("Request", await RequestPageAsync(key, loan, TempData["SettleError"] as string));
    }

    [HttpPost("settle/{key}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestPost(string key, DateTime? settlementDate)
    {
        var loan = await LoanForKeyAsync(key);
        if (loan is null) return Gone();
        try
        {
            var outcome = await _settlements.IssueAsync(loan.Id, settlementDate, SettlementRequestedVia.Portal, null, PublicBaseUrl());
            TempData["SettleNotice"] = outcome.Emailed
                ? $"Here is your settlement statement. A copy has been emailed to {outcome.Quote.Recipient}."
                : "Here is your settlement statement. Keep this page's address: it is your link.";
            return Redirect(outcome.Link + "#accept");
        }
        catch (ContractException ex)
        {
            TempData["SettleError"] = ex.Message;
            return Redirect($"/settle/{Uri.EscapeDataString(key)}");
        }
    }

    // ------------------------------------------------------------ helpers

    private async Task<Loan?> LoanForKeyAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(_secret) || key.Length != 57 || key[32] != '-') return null;
        if (!Guid.TryParseExact(key[..32], "N", out var id)) return null;
        var expected = System.Text.Encoding.ASCII.GetBytes(Mac(_secret, id));
        var given = System.Text.Encoding.ASCII.GetBytes(key[33..]);
        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, given)) return null;
        return await _db.Loans.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id);
    }

    private async Task<SettlementPageModel> PageAsync(string token, SettlementQuote q)
    {
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == q.TenantId);
        var client = await _db.Clients.AsNoTracking().FirstAsync(c => c.Id == q.ClientId);
        var loanNumber = await _db.Loans.AsNoTracking().Where(l => l.Id == q.LoanId).Select(l => l.LoanNumber).FirstAsync();
        return new SettlementPageModel(token, q, loanNumber, client.FullName, tenant.TradingName ?? tenant.Name, tenant.ContactNumber,
            HttpContext.RequestServices.GetRequiredService<ContractService>().LogoDataUri(q.TenantId),
            Sast.DateOf(DateTime.UtcNow), TempData["SettleError"] as string, TempData["SettleNotice"] as string);
    }

    private async Task<SettlementRequestModel> RequestPageAsync(string key, Loan loan, string? error)
    {
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == loan.TenantId);
        var client = await _db.Clients.AsNoTracking().FirstAsync(c => c.Id == loan.ClientId);
        return new SettlementRequestModel(key, loan.LoanNumber, client.FirstName, tenant.TradingName ?? tenant.Name,
            HttpContext.RequestServices.GetRequiredService<ContractService>().LogoDataUri(loan.TenantId),
            loan.Status == Domain.Enums.LoanStatus.Disbursed, Sast.DateOf(DateTime.UtcNow), error);
    }

    private IActionResult Gone()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        ViewData["Title"] = "Link not valid";
        return View("~/Views/QuoteLink/Gone.cshtml");
    }

    private string PublicBaseUrl() =>
        string.IsNullOrWhiteSpace(_messaging.PublicBaseUrl) ? $"{Request.Scheme}://{Request.Host}" : _messaging.PublicBaseUrl;
}

public record SettlementPageModel(string Token, SettlementQuote Quote, string LoanNumber, string ClientName, string Lender,
    string? LenderContact, string? LogoDataUri, DateTime Today, string? Error, string? Notice);

public record SettlementRequestModel(string Key, string LoanNumber, string FirstName, string Lender, string? LogoDataUri,
    bool CanSettle, DateTime Today, string? Error);
