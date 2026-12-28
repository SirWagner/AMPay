using AMPay.Domain.Credit;
using AMPay.Domain.Enums;

namespace AMPay.Tests;

public class CreditPackageDefaultsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    [Fact]
    public void EveryCustomerStartsWithOnePackagePerTier()
    {
        var packages = CreditPackageDefaults.For(Tenant);

        Assert.Equal(new[] { CreditTier.Regular, CreditTier.Gold, CreditTier.Premium, CreditTier.VehicleAsset, CreditTier.Home },
            packages.Select(p => p.Tier));
        Assert.All(packages, p => Assert.Equal(Tenant, p.TenantId));
        Assert.All(packages, p => Assert.True(p.IsActive));
    }

    [Fact]
    public void TheDefaults_AreWithinTheStatutoryCeilings()
    {
        var limits = RegulatoryCaps.Statutory;

        Assert.All(CreditPackageDefaults.For(Tenant), p =>
        {
            Assert.True(p.MonthlyInterestRate <= limits.ShortTermFirstLoanMonthlyRate, $"{p.Name} interest");
            Assert.True(p.MonthlyServiceFee <= limits.MonthlyServiceFeeMax, $"{p.Name} service fee");
            Assert.True(p.CreditLifeRate <= limits.CreditLifeMonthlyRateMax, $"{p.Name} credit life");
            Assert.True(p.MinLoanAmount < p.MaxLoanAmount, $"{p.Name} loan range");
            Assert.True(p.MinTermMonths <= p.MaxTermMonths, $"{p.Name} term range");
        });
    }

    [Fact]
    public void EachCallBuildsNewRows_SoTwoCustomersNeverShareAPackage()
    {
        var a = CreditPackageDefaults.For(Guid.NewGuid());
        var b = CreditPackageDefaults.For(Guid.NewGuid());

        Assert.Empty(a.Select(p => p.Id).Intersect(b.Select(p => p.Id)));
    }

    [Fact]
    public void Upgrade_RenamesAnOldStandardPackage_ToTheNewOneForItsTier()
    {
        var p = new AMPay.Domain.Entities.CreditPackage { TenantId = Tenant, Tier = CreditTier.Gold, Name = "Gold", MonthlyInterestRate = 0.035m };
        Assert.True(CreditPackageDefaults.Upgrade(p));
        Assert.Equal("Long Term Loan", p.Name);
        Assert.Equal(0.0235m, p.MonthlyInterestRate);
        Assert.False(CreditPackageDefaults.Upgrade(new AMPay.Domain.Entities.CreditPackage { Tier = CreditTier.Gold, Name = "Public servants" }));
    }

    [Fact]
    public void MissingFor_ACustomerWithNothing_IsAllFive() =>
        Assert.Equal(5, CreditPackageDefaults.MissingFor(Tenant, Array.Empty<(CreditTier, string)>()).Count);

    [Fact]
    public void MissingFor_OnlyAddsAbsentTiers_SoARepricedPackageIsNeverReplaced()
    {
        var missing = CreditPackageDefaults.MissingFor(Tenant, new[] { (CreditTier.Gold, "Gold") });

        Assert.Equal(new[] { CreditTier.Regular, CreditTier.Premium, CreditTier.VehicleAsset, CreditTier.Home }, missing.Select(p => p.Tier));
    }

    [Fact]
    public void MissingFor_ACompleteCustomer_IsNothing() =>
        Assert.Empty(CreditPackageDefaults.MissingFor(Tenant, new[]
        {
            (CreditTier.Regular, "Short Term Loan"), (CreditTier.Gold, "Long Term Loan"), (CreditTier.Premium, "Business Loans"),
            (CreditTier.VehicleAsset, "Vehicle and Asset Finance"), (CreditTier.Home, "Home Loans")
        }));

    [Fact]
    public void MissingFor_ATierCoveredByACustomPackage_IsNotRefilled()
    {
        // Two custom Gold packages under their own names: Gold is covered, so the standard
        // "Gold" is not added alongside them.
        var missing = CreditPackageDefaults.MissingFor(Tenant, new[]
        {
            (CreditTier.Gold, "Public servants"), (CreditTier.Gold, "Mining payroll")
        });

        Assert.Equal(new[] { "Short Term Loan", "Business Loans", "Vehicle and Asset Finance", "Home Loans" }, missing.Select(p => p.Name));
    }

    [Fact]
    public void MissingFor_SkipsAStandardPackageWhoseNameIsTaken_RegardlessOfCase()
    {
        // A custom Gold-tier package called "regular". Adding the standard Regular package
        // would break the unique name index and fail the whole startup, so it is skipped.
        var missing = CreditPackageDefaults.MissingFor(Tenant, new[] { (CreditTier.Gold, "short term loan") });

        Assert.Equal(new[] { "Business Loans", "Vehicle and Asset Finance", "Home Loans" }, missing.Select(p => p.Name));
    }
}
