using AMPay.Domain.Enums;
using AMPay.Domain.Contracts;
using AMPay.Domain.Entities;
using AMPay.Infrastructure.Contracts;
using AMPay.Infrastructure.Data;
using AMPay.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>
/// The client's side of a quote, reached by the link sent by SMS or email. The client reads
/// the cost of credit and accepts it - three consents and a PIN sent to the cell number on
/// the quote - or declines it with a reason. Same protections as <see cref="SignController"/>.
/// </summary>
[AllowAnonymous]
[Route("q/{token}")]
[EnableRateLimiting(RateLimits.PublicPages)]
public class QuoteLinkController : Controller
{
    private readonly AppDbContext _db;
    private readonly QuoteService _quotes;
    private readonly ContractService _contracts;

    public QuoteLinkController(AppDbContext db, QuoteService quotes, ContractService contracts)
    {
        _db = db;
        _quotes = quotes;
        _contracts = contracts;
    }

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.CacheControl = "no-cache, no-store";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        base.OnActionExecuting(context);
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string token)
    {
        var quote = await _quotes.FindByTokenAsync(token);
        if (quote is null) return Gone();

        await _quotes.RecordViewAsync(quote);
        if (quote.ClientAppLink is not null)
            ViewData["ClientAppLink"] = HttpContext.RequestServices.GetRequiredService<AMPay.Web.Services.ClientPortalPublisher>()
                .AccountLink(await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == quote.TenantId));
        return View(await PageAsync(token, quote, TempData["QuoteError"] as string, TempData["QuoteNotice"] as string));
    }

    [HttpPost("pin")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimits.SigningPin)]
    public async Task<IActionResult> RequestPin(string token)
    {
        var quote = await _quotes.FindByTokenAsync(token);
        if (quote is null) return Gone();

        try
        {
            var masked = await _quotes.SendPinAsync(quote);
            TempData["QuoteNotice"] = $"A PIN has been sent to {masked}. It expires in 5 minutes." +
                (_quotes.TestPin is { } p ? $" Test system - no SMS was sent. Your PIN is {p}." : "");
        }
        catch (ContractException ex)
        {
            TempData["QuoteError"] = ex.Message;
        }

        return Back(token);
    }

    [HttpPost("accept")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimits.SigningPin)]
    public async Task<IActionResult> Accept(string token, string? pin, int[]? consent,
        string? fullName = null, string? idNumber = null, bool accepted = false)
    {
        var quote = await _quotes.FindByTokenAsync(token);
        if (quote is null) return Gone();

        // One step: the agreement went with the quote, so accepting the quote signs it too.
        var contract = await OpenAgreementAsync(quote.LoanId);
        if (contract is not null && fullName is not null && _contracts.MaySign(contract))
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
            var agent = Request.Headers.UserAgent.ToString();
            try
            {
                if (!accepted) throw new ContractException("Tick the box to confirm you accept the agreement.");
                if (string.IsNullOrWhiteSpace(fullName)) throw new ContractException("Type your full name as your signature.");
                // A wrong ID number is counted on the agreement and nothing is accepted.
                if (!ContractService.IdMatches(contract, idNumber))
                    await _contracts.SignOnlineAsync(contract, null, fullName, idNumber, true, ip, agent);

                await _quotes.AcceptOnlineAsync(quote, null, consent ?? Array.Empty<int>(), ip, agent);
                await _contracts.SignOnlineAsync(contract, null, fullName, idNumber, true, ip, agent);
                TempData["QuoteNotice"] = "Thank you - you have accepted the quote and signed your credit agreement. " +
                                          "A signed copy has been emailed to you, and you can download it below.";
            }
            catch (ContractException ex)
            {
                TempData["QuoteError"] = ex.Message;
            }
            return Back(token);
        }

        try
        {
            await _quotes.AcceptOnlineAsync(
                quote, pin, consent ?? Array.Empty<int>(),
                HttpContext.Connection.RemoteIpAddress?.ToString(),
                Request.Headers.UserAgent.ToString());

        }
        catch (ContractException ex)
        {
            TempData["QuoteError"] = ex.Message;
            return Back(token);
        }

        // Straight on to the agreement: same visit, no second message.
        return await ToAgreementAsync(token, quote, "Thank you - you have accepted the quote.");
    }

    /// <summary>The agreement that goes with this quote, as a PDF: signed copy once signed.</summary>
    [HttpGet("agreement.pdf")]
    public async Task<IActionResult> AgreementPdf(string token)
    {
        var quote = await _quotes.FindByTokenAsync(token);
        if (quote is null) return Gone();

        var contract = await _db.LoanContracts.AsNoTracking()
            .Where(c => c.LoanId == quote.LoanId && c.Status != ContractStatus.Voided)
            .OrderByDescending(c => c.Issue).FirstOrDefaultAsync();
        if (contract is null) return Gone();

        var name = new string(contract.Reference.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '-').ToArray())
                   + (contract.Status == ContractStatus.Signed ? "-signed" : "") + ".pdf";
        return File(_contracts.RenderPublicPdf(contract), "application/pdf", name);
    }

    private Task<LoanContract?> OpenAgreementAsync(Guid loanId) =>
        _db.LoanContracts
            .Where(c => c.LoanId == loanId && c.Status != ContractStatus.Voided && c.Status != ContractStatus.Signed)
            .OrderByDescending(c => c.Issue).FirstOrDefaultAsync();

    /// <summary>The accepted quote's agreement: issued now if need be, and opened for signing.</summary>
    [HttpPost("agreement")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimits.SigningPin)]
    public async Task<IActionResult> Agreement(string token)
    {
        var quote = await _quotes.FindByTokenAsync(token);
        if (quote is null) return Gone();
        return await ToAgreementAsync(token, quote, null);
    }

    private async Task<IActionResult> ToAgreementAsync(string token, CreditQuote quote, string? accepted)
    {
        try
        {
            if (quote.Status != QuoteStatus.Accepted) throw new ContractException("Accept the quote first.");

            // Already signed (for example from the agreement link): nothing left to do but download it.
            var signed = await _db.LoanContracts.AsNoTracking()
                .Where(c => c.LoanId == quote.LoanId && c.Status == ContractStatus.Signed)
                .Select(c => c.Reference).FirstOrDefaultAsync();
            if (signed is not null)
            {
                TempData["QuoteNotice"] = (accepted ?? "") + $" Your credit agreement {signed} is already signed - download your copy below.";
                return Back(token);
            }

            var contractId = await _db.LoanContracts.AsNoTracking()
                .Where(c => c.LoanId == quote.LoanId && c.Status != ContractStatus.Voided && c.Status != ContractStatus.Signed)
                .OrderByDescending(c => c.CreatedUtc).Select(c => (Guid?)c.Id).FirstOrDefaultAsync();
            contractId ??= (await _contracts.IssueAsync(quote.LoanId, null)).Id;

            var path = await _contracts.ContinueFromQuoteAsync(contractId.Value);
            if (accepted is not null) TempData["SignNotice"] = accepted + " Now read your credit agreement below and sign it.";
            return Redirect(path + "#sign");
        }
        catch (ContractException)
        {
            TempData["QuoteNotice"] = (accepted ?? "") + " Your credit agreement is not ready to sign online yet - "
                                      + "the lender will send it to you.";
            return Back(token);
        }
    }

    [HttpPost("decline")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting(RateLimits.SigningPin)]
    public async Task<IActionResult> Decline(string token, string? reason, string? detail)
    {
        var quote = await _quotes.FindByTokenAsync(token);
        if (quote is null) return Gone();

        try
        {
            await _quotes.DeclineAsync(quote, reason, detail);
            TempData["QuoteNotice"] = "You have declined the quote. Nothing further will happen with this loan.";
        }
        catch (ContractException ex)
        {
            TempData["QuoteError"] = ex.Message;
        }

        return Back(token);
    }

    // ---------------------------------------------------------------- helpers

    private IActionResult Back(string token) => Redirect($"/q/{Uri.EscapeDataString(token)}#answer");

    private async Task<QuotePageModel> PageAsync(string token, CreditQuote q, string? error, string? notice)
    {
        var snapshot = QuoteService.ReadSnapshot(q).ForPublicView();
        var agreement = await _db.LoanContracts.AsNoTracking()
            .Where(c => c.LoanId == q.LoanId && c.Status != ContractStatus.Voided)
            .OrderByDescending(c => c.Issue).FirstOrDefaultAsync();
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == q.TenantId);
        var lender = tenant.TradingName ?? tenant.Name;

        ViewData["Title"] = $"Quote {q.Reference}";
        ViewData["Lender"] = lender;

        return new QuotePageModel
        {
            Token = token,
            Quote = q,
            Snapshot = snapshot,
            Lender = lender,
            LenderContact = tenant.ContactNumber,
            Consents = QuoteService.Consents(lender),
            CanAcceptOnline = q.IsOpen,
            PinSent = q.OtpHash is not null && q.OtpExpiresUtc > DateTime.UtcNow,
            MaskedMobile = ContractFormat.MaskMobile(snapshot.Borrower.Mobile),
            Stubbed = _quotes.MessagesAreStubbed,
            Error = error,
            Notice = notice,
            // A draft-wording agreement cannot be signed: the client then only accepts the quote.
            AgreementReference = agreement is not null && (agreement.Status == ContractStatus.Signed || _contracts.MaySign(agreement)) ? agreement.Reference : null,
            AgreementSigned = agreement?.Status == ContractStatus.Signed
        };
    }

    private IActionResult Gone()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        ViewData["Title"] = "Link not valid";
        return View("Gone");
    }
}
