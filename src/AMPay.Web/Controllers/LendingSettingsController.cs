using System.ComponentModel.DataAnnotations;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using AMPay.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>
/// A lender's own lending figures: the capital set aside to lend, how long clients may
/// cancel after payout, and how often a client's good-to-go flag is rechecked.
/// </summary>
[Authorize(Policy = AppPolicies.TenantAdministration)]
public class LendingSettingsController : Controller
{
    private readonly AppDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly IMemoryCache _cache;

    public LendingSettingsController(AppDbContext db, ICurrentTenant tenant, IMemoryCache cache)
    {
        _db = db;
        _tenant = tenant;
        _cache = cache;
    }

    public async Task<IActionResult> Index()
    {
        ViewData["Title"] = "Lending settings";
        await _tenant.LoadAsync();
        if (_tenant.TenantId is null)
        {
            TempData["Info"] = "Choose a customer account to manage its lending settings.";
            return RedirectToAction("Index", "Tenants");
        }

        var t = await _db.Tenants.AsNoTracking().FirstAsync(x => x.Id == _tenant.TenantId);
        ViewBag.TenantName = t.TradingName ?? t.Name;
        return View(new LendingSettingsModel
        {
            LendingCapital = t.LendingCapital,
            CoolingOffBusinessDays = t.CoolingOffBusinessDays,
            ScreeningRecheckDays = t.ScreeningRecheckDays,
            VatRegistered = t.VatRegistered,
            VatNumber = t.VatNumber,
            YearStartMonth = t.YearStartMonth,
            YearStartDay = t.YearStartDay,
            PriorLoansThisLenderOnly = t.PriorLoansThisLenderOnly,
            InterestOnInitiationFee = t.InterestOnInitiationFee,
            KeepInitiationFeeOnSettlement = t.KeepInitiationFeeOnSettlement,
            CpiFullMonthForPart = t.CpiFullMonthForPart,
            ServiceFeeAfterFinalDue = t.ServiceFeeAfterFinalDue,
            CpiAfterFinalDue = t.CpiAfterFinalDue,
            DevelopmentalCreditProvider = t.DevelopmentalCreditProvider,
            EarlyTerminationCharge = t.EarlyTerminationCharge,
            CpiProvider = t.CpiProvider,
            ReminderDaysBefore = t.ReminderDaysBefore,
            MissedDaysAfter = t.MissedDaysAfter,
            HelpDaysAfter = t.HelpDaysAfter,
            LateLetterDaysAfter = t.LateLetterDaysAfter,
            DefaultNoticeBusinessDaysAfter = t.DefaultNoticeBusinessDaysAfter,
            OtpMinutes = t.OtpMinutes,
            SignatoryName = t.SignatoryName,
            SignatoryTitle = t.SignatoryTitle,
            BankDetailsForLetters = t.BankDetailsForLetters,
            BureauName = t.BureauName,
            AutoMessagesOn = t.AutoMessagesOn,
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(LendingSettingsModel model)
    {
        ViewData["Title"] = "Lending settings";
        await _tenant.LoadAsync();
        if (_tenant.TenantId is null) return RedirectToAction("Index", "Tenants");

        var t = await _db.Tenants.FirstAsync(x => x.Id == _tenant.TenantId);
        if (!ModelState.IsValid)
        {
            ViewBag.TenantName = t.TradingName ?? t.Name;
            return View(model);
        }

        t.LendingCapital = model.LendingCapital;
        t.CoolingOffBusinessDays = model.CoolingOffBusinessDays;
        t.ScreeningRecheckDays = model.ScreeningRecheckDays;
        // Turning automatic messages on starts from today: nothing is sent about the past.
        if (model.AutoMessagesOn && !t.AutoMessagesOn) t.AutoMessagesFrom = AMPay.Domain.Reporting.Sast.DateOf(DateTime.UtcNow);
        t.VatRegistered = model.VatRegistered;
        t.VatNumber = model.VatNumber;
        t.YearStartMonth = model.YearStartMonth;
        t.YearStartDay = model.YearStartDay;
        t.PriorLoansThisLenderOnly = model.PriorLoansThisLenderOnly;
        t.InterestOnInitiationFee = model.InterestOnInitiationFee;
        t.KeepInitiationFeeOnSettlement = model.KeepInitiationFeeOnSettlement;
        t.CpiFullMonthForPart = model.CpiFullMonthForPart;
        t.ServiceFeeAfterFinalDue = model.ServiceFeeAfterFinalDue;
        t.CpiAfterFinalDue = model.CpiAfterFinalDue;
        t.DevelopmentalCreditProvider = model.DevelopmentalCreditProvider;
        t.EarlyTerminationCharge = model.EarlyTerminationCharge;
        t.CpiProvider = string.IsNullOrWhiteSpace(model.CpiProvider) ? "Universal" : model.CpiProvider.Trim();
        t.ReminderDaysBefore = model.ReminderDaysBefore;
        t.MissedDaysAfter = model.MissedDaysAfter;
        t.HelpDaysAfter = model.HelpDaysAfter;
        t.LateLetterDaysAfter = model.LateLetterDaysAfter;
        t.DefaultNoticeBusinessDaysAfter = model.DefaultNoticeBusinessDaysAfter;
        t.OtpMinutes = model.OtpMinutes;
        t.SignatoryName = model.SignatoryName;
        t.SignatoryTitle = model.SignatoryTitle;
        t.BankDetailsForLetters = model.BankDetailsForLetters;
        t.BureauName = model.BureauName;
        t.AutoMessagesOn = model.AutoMessagesOn;
        t.VatNumber = string.IsNullOrWhiteSpace(model.VatNumber) ? null : model.VatNumber.Trim();
        t.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        // Show the change straight away rather than after the dashboard's minute is up.
        _cache.Remove(LenderDashboardService.CacheKey(t.Id));

        TempData["Success"] = "Lending settings saved.";
        return RedirectToAction(nameof(Index));
    }
}

public class LendingSettingsModel
{
    /// <summary>Empty means "not set": the dashboard then shows no capital figure rather than a guess.</summary>
    [Display(Name = "Capital set aside for lending (R)")]
    [Range(0, 1_000_000_000, ErrorMessage = "Enter an amount of R 0 or more.")]
    public decimal? LendingCapital { get; set; }

    [Display(Name = "Cooling-off period (business days)")]
    [Range(0, 30, ErrorMessage = "Enter between 0 and 30 business days.")]
    public int CoolingOffBusinessDays { get; set; } = 5;

    /// <summary>0 switches the automatic recheck off.</summary>
    [Display(Name = "Recheck good-to-go every (days)")]
    [Range(0, 365, ErrorMessage = "Enter between 0 and 365 days.")]
    public int ScreeningRecheckDays { get; set; } = 30;

    // ---- Loan charges (27 December 2026 notes, section 9)
    [Display(Name = "VAT registered")] public bool VatRegistered { get; set; }
    [Display(Name = "VAT number"), StringLength(20)] public string? VatNumber { get; set; }
    [Display(Name = "Year starts: month"), Range(1, 12)] public int YearStartMonth { get; set; } = 1;
    [Display(Name = "Year starts: day"), Range(1, 28)] public int YearStartDay { get; set; } = 1;
    [Display(Name = "Count earlier loans from this lender only")] public bool PriorLoansThisLenderOnly { get; set; } = true;
    [Display(Name = "Charge interest on the initiation fee")] public bool InterestOnInitiationFee { get; set; }
    [Display(Name = "Keep the initiation fee on early settlement")] public bool KeepInitiationFeeOnSettlement { get; set; } = true;
    [Display(Name = "Charge CPI for part of a month as a full month")] public bool CpiFullMonthForPart { get; set; } = true;
    [Display(Name = "Service fee after the final due date")] public bool ServiceFeeAfterFinalDue { get; set; } = true;
    [Display(Name = "CPI after the final due date")] public bool CpiAfterFinalDue { get; set; }
    [Display(Name = "Registered as a developmental credit provider")] public bool DevelopmentalCreditProvider { get; set; }
    [Display(Name = "Early termination charge (home loans, or R250,000 and over)")] public bool EarlyTerminationCharge { get; set; }
    [Display(Name = "Credit life provider"), StringLength(100)] public string? CpiProvider { get; set; } = "Universal";

    // ---- Client messages (LoanFlow client messages, section 4)
    [Display(Name = "Send automatic client messages")] public bool AutoMessagesOn { get; set; }
    [Display(Name = "Reminder: days before the due date"), Range(1, 10)] public int ReminderDaysBefore { get; set; } = 3;
    [Display(Name = "Missed payment: days after"), Range(1, 10)] public int MissedDaysAfter { get; set; } = 1;
    [Display(Name = "Offer of help: days after"), Range(1, 30)] public int HelpDaysAfter { get; set; } = 5;
    [Display(Name = "Late letter: days after"), Range(1, 30)] public int LateLetterDaysAfter { get; set; } = 7;
    [Display(Name = "Default notice: business days after"), Range(1, 60)] public int DefaultNoticeBusinessDaysAfter { get; set; } = 10;
    [Display(Name = "Signing code lasts (minutes)"), Range(1, 60)] public int OtpMinutes { get; set; } = 10;

    // ---- Letter details
    [Display(Name = "Letters signed by"), StringLength(100)] public string? SignatoryName { get; set; }
    [Display(Name = "Signatory's title"), StringLength(100)] public string? SignatoryTitle { get; set; }
    [Display(Name = "Bank details for payments"), StringLength(300)] public string? BankDetailsForLetters { get; set; }
    [Display(Name = "Credit bureau"), StringLength(100)] public string? BureauName { get; set; } = "Experian";
}

