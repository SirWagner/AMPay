using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using AMPay.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>
/// The LoanFlow client messages: what is scheduled, held, waiting for an SMS provider, waiting to
/// be posted, and what went. Staff release held messages, cancel, record posting and delivery of
/// the registered letters, print them, and edit the wording.
/// </summary>
[Authorize(Policy = AppPolicies.TenantAdministration)]
public class ClientMessagesController : Controller
{
    private readonly AppDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly ClientMessageService _messages;
    private readonly ClientMessagePlanner _planner;
    private readonly RegulatoryCapsProvider _caps;
    private readonly UserManager<ApplicationUser> _users;

    public ClientMessagesController(AppDbContext db, ICurrentTenant tenant, ClientMessageService messages,
        ClientMessagePlanner planner, RegulatoryCapsProvider caps, UserManager<ApplicationUser> users)
    {
        _db = db;
        _tenant = tenant;
        _messages = messages;
        _planner = planner;
        _caps = caps;
        _users = users;
    }

    public static readonly (string Key, string Label, ClientMessageStatus[] Statuses)[] Tabs =
    {
        ("attention", "Needs attention", new[] { ClientMessageStatus.Held, ClientMessageStatus.ToReview, ClientMessageStatus.Failed }),
        ("post", "Letters to post", new[] { ClientMessageStatus.ToPost, ClientMessageStatus.Posted }),
        ("scheduled", "Scheduled", new[] { ClientMessageStatus.Scheduled }),
        ("sms", "Waiting for SMS provider", new[] { ClientMessageStatus.WaitingForProvider }),
        ("done", "Sent and delivered", new[] { ClientMessageStatus.Sent, ClientMessageStatus.Delivered }),
        ("cancelled", "Cancelled", new[] { ClientMessageStatus.Cancelled })
    };

    private async Task<Guid?> TenantAsync()
    {
        await _tenant.LoadAsync();
        return _tenant.TenantId;
    }

    public async Task<IActionResult> Index(string? tab, Guid? clientId)
    {
        ViewData["Title"] = "Client messages";
        if (await TenantAsync() is not { } tenantId)
        {
            TempData["Info"] = "Choose a customer account to see its client messages.";
            return RedirectToAction("Index", "Tenants");
        }

        var current = Tabs.FirstOrDefault(t => t.Key == tab);
        if (current.Key is null) current = Tabs[0];
        var all = _db.ClientMessages.AsNoTracking().Where(m => m.TenantId == tenantId);
        if (clientId is not null) all = all.Where(m => m.ClientId == clientId);

        var counts = await all.GroupBy(m => m.Status).Select(g => new { g.Key, N = g.Count() }).ToListAsync();
        ViewBag.Counts = Tabs.ToDictionary(t => t.Key, t => counts.Where(c => t.Statuses.Contains(c.Key)).Sum(c => c.N));
        ViewBag.Tab = current.Key;
        ViewBag.ClientId = clientId;
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId);
        ViewBag.AutoOn = tenant.AutoMessagesOn;

        var statuses = current.Statuses;
        var list = await all.Where(m => statuses.Contains(m.Status)).Include(m => m.Client).Include(m => m.Loan)
            .OrderByDescending(m => m.CreatedUtc).Take(300).ToListAsync();
        return View(list);
    }

    /// <summary>Plans what is due now and sends what may go, without waiting for the timer.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RunNow()
    {
        if (await TenantAsync() is not { } tenantId) return Forbid();
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId);
        if (!tenant.AutoMessagesOn)
        {
            TempData["Info"] = "Automatic client messages are off. Turn them on under Lending settings first.";
            return RedirectToAction(nameof(Index));
        }
        var queued = await _planner.PlanAsync(DateTime.UtcNow);
        var sent = await _messages.DeliverDueAsync(DateTime.UtcNow);
        TempData["Success"] = $"Queued {queued} message(s); {sent} went out or joined the SMS queue.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<ClientMessage?> FindAsync(Guid id)
    {
        if (await TenantAsync() is not { } tenantId) return null;
        return await _db.ClientMessages.FirstOrDefaultAsync(m => m.Id == id && m.TenantId == tenantId);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(Guid id, string? tab)
    {
        var m = await FindAsync(id);
        if (m is null) return NotFound();
        if (m.Status is ClientMessageStatus.Sent or ClientMessageStatus.Delivered or ClientMessageStatus.Posted)
            TempData["Error"] = "This message has already gone.";
        else
        {
            m.Status = ClientMessageStatus.Cancelled;
            m.Note = "Cancelled by staff.";
            m.HandledByUserId = _users.GetUserId(User);
            await _db.SaveChangesAsync();
            TempData["Success"] = $"{m.Code} cancelled.";
        }
        return RedirectToAction(nameof(Index), new { tab });
    }

    /// <summary>Fills a held message again from today's details; it goes only if nothing is still empty.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Release(Guid id, string? tab)
    {
        var m = await FindAsync(id);
        if (m is null) return NotFound();
        if (m.Status is not (ClientMessageStatus.Held or ClientMessageStatus.ToReview or ClientMessageStatus.Failed))
            return RedirectToAction(nameof(Index), new { tab });

        var client = await _db.Clients.Include(c => c.Addresses).FirstAsync(c => c.Id == m.ClientId);
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == m.TenantId);
        var loan = m.LoanId is null ? null : await _db.Loans.Include(l => l.Schedule).Include(l => l.Collections).FirstAsync(l => l.Id == m.LoanId);

        // What was filled in when it was queued stays (a payment amount, the notice dates); only the gaps are filled from today's details.
        var fields = await _messages.FieldsAsync(tenant, client, loan, HttpContext.RequestAborted);
        var (body, missing) = MessageFields.Fill(m.Body, fields);
        var missingList = missing.ToList();
        string? heading = m.Heading;
        if (heading is not null)
        {
            var (h, m2) = MessageFields.Fill(heading, fields);
            heading = h;
            missingList.AddRange(m2.Except(missingList));
        }
        var to = string.IsNullOrWhiteSpace(m.To) ? ClientMessageService.To(client, m.Channel, m.Code) : m.To;
        if (string.IsNullOrWhiteSpace(to)) missingList.Add("address to send to");

        if (missingList.Count > 0)
        {
            missing = missingList;
            m.Note = "Still empty: " + string.Join(", ", missing) + ".";
            TempData["Error"] = $"{m.Code} cannot go yet: {string.Join(", ", missing)} still empty.";
        }
        else
        {
            m.To = to; m.Body = body; m.Heading = heading;
            m.Status = m.Channel == MessageChannel.Letter ? ClientMessageStatus.ToPost : ClientMessageStatus.Scheduled;
            m.ScheduledForUtc = DateTime.UtcNow;
            m.Note = m.Status == ClientMessageStatus.ToPost ? "Print and send by registered mail or deliver by hand." : "Released by staff.";
            m.HandledByUserId = _users.GetUserId(User);
            TempData["Success"] = $"{m.Code} released.";
        }
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Index), new { tab });
    }

    /// <summary>A registered letter was posted (or handed over). The default notice adds the letter fee and tells the client by SMS (C4).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkPosted(Guid id, DateTime? postedOn, string? trackingNumber, bool byHand, string? tab)
    {
        var m = await FindAsync(id);
        if (m is null) return NotFound();
        if (m.Status != ClientMessageStatus.ToPost) return RedirectToAction(nameof(Index), new { tab });
        if (!byHand && string.IsNullOrWhiteSpace(trackingNumber))
        {
            TempData["Error"] = "Enter the registered mail tracking number, or tick delivered by hand.";
            return RedirectToAction(nameof(Index), new { tab });
        }

        var today = Sast.DateOf(DateTime.UtcNow);
        var day = (postedOn ?? today).Date;
        if (day > today) day = today;
        m.Status = ClientMessageStatus.Posted;
        m.PostedOn = day;
        m.TrackingNumber = byHand ? "By hand" : trackingNumber!.Trim();
        m.SentUtc = DateTime.UtcNow;
        m.HandledByUserId = _users.GetUserId(User);

        if (m.Code == "L4" && m.LoanId is { } loanId)
        {
            var caps = await _caps.ForDateAsync(day);
            _db.LoanCharges.Add(new LoanCharge
            {
                TenantId = m.TenantId, LoanId = loanId, Kind = LoanChargeKind.DefaultLetter, Amount = caps.DefaultLetterFee,
                ChargeDate = day, Description = "Default notice (section 129) letter fee", ProofReference = m.TrackingNumber,
                CreatedByUserId = m.HandledByUserId
            });
            await _messages.QueueAsync(m.ClientId, loanId, "C4", $"C4:{m.Id}");
        }

        await _db.SaveChangesAsync();
        TempData["Success"] = m.Code == "L4"
            ? $"L4 recorded as posted. The R {(await _caps.ForDateAsync(day)).DefaultLetterFee:N2} letter fee was added and the C4 SMS queued."
            : $"{m.Code} recorded as posted.";
        return RedirectToAction(nameof(Index), new { tab });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkDelivered(Guid id, DateTime? deliveredOn, string? deliveredTo, string? tab)
    {
        var m = await FindAsync(id);
        if (m is null) return NotFound();
        if (m.Status != ClientMessageStatus.Posted) return RedirectToAction(nameof(Index), new { tab });
        var today = Sast.DateOf(DateTime.UtcNow);
        var day = (deliveredOn ?? today).Date;
        if (day > today || (m.PostedOn is { } p && day < p))
        {
            TempData["Error"] = "The delivery date must be between the posting date and today.";
            return RedirectToAction(nameof(Index), new { tab });
        }
        m.Status = ClientMessageStatus.Delivered;
        m.DeliveredOn = day;
        m.DeliveredTo = string.IsNullOrWhiteSpace(deliveredTo) ? null : deliveredTo.Trim();
        m.DeliveryResult = "Delivered " + ClientMessageService.Day(day) + (m.DeliveredTo is null ? "" : ", signed for by " + m.DeliveredTo);
        m.HandledByUserId = _users.GetUserId(User);
        await _db.SaveChangesAsync();
        TempData["Success"] = $"{m.Code} recorded as delivered.";
        return RedirectToAction(nameof(Index), new { tab });
    }

    /// <summary>A letter laid out for printing, with the lender's header.</summary>
    public async Task<IActionResult> Print(Guid id)
    {
        var m = await FindAsync(id);
        if (m is null) return NotFound();
        ViewBag.Tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == m.TenantId);
        ViewBag.Client = await _db.Clients.AsNoTracking().FirstAsync(c => c.Id == m.ClientId);
        return View(m);
    }

    // ------------------------------------------------------------------ wording

    public async Task<IActionResult> Templates()
    {
        ViewData["Title"] = "Client message wording";
        if (await TenantAsync() is not { } tenantId) return RedirectToAction("Index", "Tenants");
        var list = await _db.MessageTemplates.AsNoTracking().Where(t => t.TenantId == tenantId).ToListAsync();
        return View(list.OrderBy(t => t.Code[0]).ThenBy(t => int.TryParse(t.Code[1..], out var n) ? n : 0).ToList());
    }

    public async Task<IActionResult> EditTemplate(Guid id)
    {
        ViewData["Title"] = "Edit client message";
        if (await TenantAsync() is not { } tenantId) return RedirectToAction("Index", "Tenants");
        var t = await _db.MessageTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        return t is null ? NotFound() : View(t);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> EditTemplate(Guid id, string body, string? heading, bool enabled)
    {
        if (await TenantAsync() is not { } tenantId) return Forbid();
        var t = await _db.MessageTemplates.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        if (t is null) return NotFound();
        if (string.IsNullOrWhiteSpace(body))
        {
            TempData["Error"] = "The message cannot be empty.";
            return RedirectToAction(nameof(EditTemplate), new { id });
        }
        var known = MessageTemplateDefaults.All.SelectMany(d => MessageFields.Names(d.Body + " " + d.Heading))
            .Concat(new[] { "SignatoryName", "SignatoryTitle", "LenderLegalName", "LenderNCRNumber" }).ToHashSet();
        var unknown = MessageFields.Names(body + " " + heading).Where(n => !known.Contains(n)).ToList();
        if (unknown.Count > 0)
        {
            TempData["Error"] = "Unknown field(s): " + string.Join(", ", unknown.Select(u => "{" + u + "}")) + ". Use the fields listed under the box.";
            return RedirectToAction(nameof(EditTemplate), new { id });
        }
        t.Body = body.Replace("\r\n", "\n").Trim();
        t.Heading = string.IsNullOrWhiteSpace(heading) ? null : heading.Trim();
        // The default notice and the bureau notice are legal requirements: they cannot be switched off.
        t.Enabled = enabled || MessageTemplateDefaults.RegisteredOnly.Contains(t.Code);
        t.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        TempData["Success"] = $"{t.Code} saved. Messages already queued keep the wording they were made with.";
        return RedirectToAction(nameof(Templates));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetTemplate(Guid id)
    {
        if (await TenantAsync() is not { } tenantId) return Forbid();
        var t = await _db.MessageTemplates.FirstOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId);
        var d = MessageTemplateDefaults.All.FirstOrDefault(x => x.Code == t?.Code);
        if (t is null || d is null) return NotFound();
        t.Body = d.Body; t.Heading = d.Heading; t.Enabled = true; t.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        TempData["Success"] = $"{t.Code} reset to the standard wording.";
        return RedirectToAction(nameof(EditTemplate), new { id });
    }
}
