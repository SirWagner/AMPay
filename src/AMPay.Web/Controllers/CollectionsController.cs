using AMPay.Domain.Enums;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using AMPay.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>Debit runs: what is due on a day, sending it to Netcash, the load report, and the results.</summary>
[Authorize(Policy = AppPolicies.CanCapture)]
public class CollectionsController : Controller
{
    private readonly AppDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly CollectionRunService _runs;

    public CollectionsController(AppDbContext db, ICurrentTenant tenant, CollectionRunService runs)
    {
        _db = db;
        _tenant = tenant;
        _runs = runs;
    }

    public async Task<IActionResult> Index(DateTime? date)
    {
        ViewData["Title"] = "Collections";
        await _tenant.LoadAsync();
        if (_tenant.TenantId is not { } tenantId)
        {
            TempData["Info"] = "Choose a customer account to run its collections.";
            return RedirectToAction("Index", "Tenants");
        }

        var earliest = CollectionRunService.EarliestActionDate(Sast.DateOf(DateTime.UtcNow));
        var day = (date ?? earliest).Date;
        ViewBag.Date = day;
        ViewBag.Earliest = earliest;
        ViewBag.Due = await _runs.DueAsync(tenantId, day);
        ViewBag.Batches = await _db.NetcashBatches.AsNoTracking().Include(b => b.Errors)
            .Where(b => b.TenantId == tenantId && (b.Instruction == NifInstructions.TwoDay || b.Instruction == NifInstructions.DebiCheck))
            .OrderByDescending(b => b.CreatedUtc).Take(20).ToListAsync();
        ViewBag.Waiting = await _db.LoanCollections.AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.NetcashBatchId != null && c.Status == CollectionStatus.Scheduled)
            .GroupBy(c => c.NetcashBatchId!.Value).ToDictionaryAsync(g => g.Key, g => g.Count());
        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Run(DateTime date)
    {
        await _tenant.LoadAsync();
        if (_tenant.TenantId is not { } tenantId) return RedirectToAction(nameof(Index));
        TempData["Info"] = string.Join(" ", await _runs.CreateRunAsync(tenantId, date, User.Identity?.Name));
        return RedirectToAction(nameof(Index), new { date = date.ToString("yyyy-MM-dd") });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Report(Guid id)
    {
        if (await BatchAsync(id) is null) return NotFound();
        TempData["Info"] = await _runs.ReportAsync(id);
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Results(Guid id)
    {
        var batch = await BatchAsync(id);
        if (batch is null) return NotFound();
        ViewData["Title"] = "Debit results";
        ViewBag.Batch = batch;
        return View(await _db.LoanCollections.AsNoTracking().Include(c => c.Loan).ThenInclude(l => l!.Client)
            .Where(c => c.NetcashBatchId == id).OrderBy(c => c.Loan!.LoanNumber).ToListAsync());
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Results(Guid id, Dictionary<Guid, string?> unpaid)
    {
        if (await BatchAsync(id) is null) return NotFound();
        TempData["Info"] = await _runs.RecordResultsAsync(id, unpaid);
        return RedirectToAction(nameof(Index));
    }

    private async Task<Domain.Entities.NetcashBatch?> BatchAsync(Guid id)
    {
        var batch = await _db.NetcashBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id);
        if (batch is null) return null;
        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(batch.TenantId);
        return batch;
    }
}

/// <summary>The two collection instructions, for the batch list.</summary>
public static class NifInstructions
{
    public const string TwoDay = AMPay.Infrastructure.Netcash.NifInstruction.TwoDay;
    public const string DebiCheck = AMPay.Infrastructure.Netcash.CollectionFile.DebiCheckInstruction;
}
