using AMPay.Domain.Entities;
using AMPay.Domain.Enums;

namespace AMPay.Domain.Credit;

/// <summary>
/// The five LoanFlow packages every lender starts with ("New Packages - LoanFlow loan charges",
/// 27 December 2026). Short Term and Long Term are open for lending; Business, Vehicle and
/// Asset Finance, and Home Loans show as coming soon.
/// <para>
/// Fees here are before VAT: the engine adds 15% for a VAT-registered lender, which gives the
/// R16 and R69 service fees in the notes. Every value is a starting point the lender may change,
/// and each is held to the legal maximum when a loan is priced.
/// </para>
/// </summary>
public static class CreditPackageDefaults
{
    /// <summary>The names the three packages had before 27 December 2026, upgraded in place on start-up.</summary>
    public static readonly IReadOnlyDictionary<string, CreditTier> OldNames = new Dictionary<string, CreditTier>(StringComparer.OrdinalIgnoreCase)
    {
        ["Regular"] = CreditTier.Regular, ["Gold"] = CreditTier.Gold, ["Premium"] = CreditTier.Premium
    };

    public static IReadOnlyList<CreditPackage> For(Guid tenantId) => new[]
    {
        new CreditPackage
        {
            TenantId = tenantId, Tier = CreditTier.Regular, Name = "Short Term Loan",
            Description = "R500 to R8,000 over 1 to 6 months. 5% a month on the first loan in the calendar year, 3% on later ones.",
            MonthlyInterestRate = 0.05m, MonthlyServiceFee = 13.91m, InitiationFeeRate = 0.15m, CreditLifeRate = 0.0045m,
            MinLoanAmount = 500m, MaxLoanAmount = 8_000m, MinTermMonths = 1, MaxTermMonths = 6, RepoMargin = 0.21m
        },
        new CreditPackage
        {
            TenantId = tenantId, Tier = CreditTier.Gold, Name = "Long Term Loan",
            Description = "R2,000 to R20,000 over up to 12 months. 2.35% a month (28.2% a year).",
            MonthlyInterestRate = 0.0235m, MonthlyServiceFee = 13.91m, InitiationFeeRate = 0.15m, CreditLifeRate = 0.0045m,
            MinLoanAmount = 2_000m, MaxLoanAmount = 20_000m, MinTermMonths = 1, MaxTermMonths = 12, RepoMargin = 0.21m
        },
        new CreditPackage
        {
            TenantId = tenantId, Tier = CreditTier.Premium, Name = "Business Loans", ComingSoon = true,
            Description = "R20,000 to R250,000 over 6 to 36 months. 2.35% a month.",
            MonthlyInterestRate = 0.0235m, MonthlyServiceFee = 60m, InitiationFeeRate = 0.15m, CreditLifeRate = 0.0045m,
            MinLoanAmount = 20_000m, MaxLoanAmount = 250_000m, MinTermMonths = 6, MaxTermMonths = 36, RepoMargin = 0.21m
        },
        new CreditPackage
        {
            TenantId = tenantId, Tier = CreditTier.VehicleAsset, Name = "Vehicle and Asset Finance", ComingSoon = true,
            Description = "R20,000 to R300,000 over up to 60 months. 2.02% a month.",
            MonthlyInterestRate = 0.0202m, MonthlyServiceFee = 60m, InitiationFeeRate = 0.15m, CreditLifeRate = 0.0045m,
            MinLoanAmount = 20_000m, MaxLoanAmount = 300_000m, MinTermMonths = 1, MaxTermMonths = 60, RepoMargin = 0.17m
        },
        new CreditPackage
        {
            TenantId = tenantId, Tier = CreditTier.Home, Name = "Home Loans", ComingSoon = true,
            Description = "R100,000 to R500,000 over up to 240 months. 1.60% a month.",
            MonthlyInterestRate = 0.016m, MonthlyServiceFee = 60m, InitiationFeeRate = 0.15m, CreditLifeRate = 0.002m,
            MinLoanAmount = 100_000m, MaxLoanAmount = 500_000m, MinTermMonths = 1, MaxTermMonths = 240, RepoMargin = 0.12m,
            InitiationFeeBase = 1_100m, InitiationFeeThreshold = 10_000m, InitiationFeeMax = 5_250m
        }
    };

    /// <summary>
    /// The standard packages this lender is missing: one for each tier that has no package at
    /// all. Safe to run more than once, and never touches a package a lender has repriced. A
    /// standard package whose name is already taken is skipped: names are unique per lender.
    /// </summary>
    public static IReadOnlyList<CreditPackage> MissingFor(
        Guid tenantId, IEnumerable<(CreditTier Tier, string Name)> existing)
    {
        var list = existing.ToList();
        var tiers = list.Select(e => e.Tier).ToHashSet();
        var names = list.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return For(tenantId)
            .Where(p => !tiers.Contains(p.Tier) && !names.Contains(p.Name))
            .ToList();
    }

    /// <summary>
    /// Brings a package still called Regular, Gold or Premium up to the new package for its tier.
    /// Loans already raised keep the terms saved on them, so nothing they owe changes.
    /// </summary>
    public static bool Upgrade(CreditPackage p)
    {
        if (!OldNames.TryGetValue(p.Name, out var tier) || tier != p.Tier) return false;
        var n = For(p.TenantId).First(d => d.Tier == p.Tier);
        p.Name = n.Name; p.Description = n.Description; p.ComingSoon = n.ComingSoon;
        p.MonthlyInterestRate = n.MonthlyInterestRate; p.MonthlyServiceFee = n.MonthlyServiceFee;
        p.InitiationFeeRate = n.InitiationFeeRate; p.CreditLifeRate = n.CreditLifeRate;
        p.MinLoanAmount = n.MinLoanAmount; p.MaxLoanAmount = n.MaxLoanAmount;
        p.MinTermMonths = n.MinTermMonths; p.MaxTermMonths = n.MaxTermMonths; p.RepoMargin = n.RepoMargin;
        return true;
    }
}
