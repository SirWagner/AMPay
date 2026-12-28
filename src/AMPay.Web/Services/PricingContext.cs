using AMPay.Domain.Credit;
using AMPay.Domain.Enums;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Credit;
using AMPay.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Services;

/// <summary>
/// Everything about the lender and the client that a price depends on besides the package: the
/// caps in force today, the lender's charge settings (VAT and the rest), and how many short-term
/// loans the client has already had this calendar year (5% first, 3% after).
/// </summary>
public class PricingContext
{
    private readonly AppDbContext _db;
    private readonly RegulatoryCapsProvider _caps;

    public PricingContext(AppDbContext db, RegulatoryCapsProvider caps)
    {
        _db = db;
        _caps = caps;
    }

    public async Task<LoanQuoteRequest> RequestAsync(
        Guid tenantId, Guid clientId, decimal principal, int instalments, DateTime firstCollection,
        Guid? excludingLoanId = null, FeeOverride? feeOverride = null, CancellationToken ct = default)
    {
        var today = Sast.DateOf(DateTime.UtcNow);
        var caps = await _caps.ForDateAsync(today, ct);
        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == tenantId, ct);
        var rules = LoanAccounts.RulesFor(tenant);

        return new LoanQuoteRequest(principal, instalments, firstCollection)
        {
            Caps = caps,
            Rules = rules,
            VatRegistered = rules.VatRegistered,
            PriorShortTermLoansThisYear = await PriorShortTermLoansAsync(tenantId, clientId, today, rules, caps, excludingLoanId, ct),
            Override = feeOverride,
            PayoutDate = today
        };
    }

    /// <summary>
    /// Earlier short-term agreements this calendar year for the same ID number, open or settled.
    /// Declined applications and agreements never paid out do not count (charge notes, section 3).
    /// </summary>
    public async Task<int> PriorShortTermLoansAsync(Guid tenantId, Guid clientId, DateTime today, LendingRules rules,
        RegulatoryCaps caps, Guid? excludingLoanId = null, CancellationToken ct = default)
    {
        var idNumber = await _db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.IdNumber).FirstOrDefaultAsync(ct);
        var sameClient = string.IsNullOrWhiteSpace(idNumber)
            ? _db.Clients.Where(c => c.Id == clientId).Select(c => c.Id)
            : _db.Clients.Where(c => c.IdNumber == idNumber && (!rules.PriorLoansThisLenderOnly || c.TenantId == tenantId)).Select(c => c.Id);

        var yearStart = rules.YearStart(today);
        var yearStartUtc = Sast.StartUtc(yearStart);
        return await _db.Loans.AsNoTracking().CountAsync(l =>
            sameClient.Contains(l.ClientId) && l.Id != excludingLoanId &&
            (!rules.PriorLoansThisLenderOnly || l.TenantId == tenantId) &&
            l.DisbursedUtc != null &&
            (l.Status == LoanStatus.Disbursed || l.Status == LoanStatus.Settled || l.Status == LoanStatus.WrittenOff) &&
            (l.AgreementDate != null ? l.AgreementDate >= yearStart : l.DisbursedUtc >= yearStartUtc) &&
            l.Principal <= caps.ShortTermMaxPrincipal && l.NumberOfInstalments <= caps.ShortTermMaxMonths, ct);
    }
}
