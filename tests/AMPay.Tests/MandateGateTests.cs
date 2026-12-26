using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Infrastructure.Data;
using AMPay.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Tests;

/// <summary>No debit mandate before the client has accepted the quote and signed the agreement.</summary>
public class MandateGateTests
{
    [Theory]
    [InlineData(QuoteStatus.Sent, ContractStatus.Sent, "quote")]
    [InlineData(QuoteStatus.Accepted, ContractStatus.Viewed, "agreement")]
    [InlineData(QuoteStatus.Viewed, ContractStatus.Signed, "quote")]
    [InlineData(QuoteStatus.Accepted, ContractStatus.Signed, null)]
    public async Task TheMandateWaitsForBothDocuments(QuoteStatus quote, ContractStatus contract, string? missing)
    {
        await using var db = Db();
        var loan = new Loan { LoanNumber = "LN-1", Status = LoanStatus.Approved };
        db.CreditQuotes.Add(new CreditQuote { LoanId = loan.Id, Status = quote });
        db.LoanContracts.Add(new LoanContract { LoanId = loan.Id, Status = contract });
        await db.SaveChangesAsync();

        var problem = await MandateGate.ProblemForAsync(db, loan);

        if (missing is null) Assert.Null(problem);
        else Assert.Contains(missing, problem);
    }

    [Fact]
    public async Task NoDocumentsAtAll_Blocks()
    {
        await using var db = Db();
        Assert.NotNull(await MandateGate.ProblemForAsync(db, new Loan { LoanNumber = "LN-1", Status = LoanStatus.Approved }));
    }

    [Fact]
    public void AReissuedDocument_MustBeSignedAgain_ButAVoidedOneDoesNotCount()
    {
        var signed = new LoanContract { Issue = 1, Status = ContractStatus.Signed };
        Assert.False(MandateGate.IsSigned(new[] { signed, new LoanContract { Issue = 2, Status = ContractStatus.Sent } }));
        Assert.True(MandateGate.IsSigned(new[] { signed, new LoanContract { Issue = 2, Status = ContractStatus.Voided } }));
    }

    [Fact]
    public async Task ALoanWithAWorkingMandate_CannotGetAnother()
    {
        await using var db = Db();
        var m = new DebiCheckMandate { Status = MandateStatus.AwaitingDebtorAuthentication };
        db.Mandates.Add(m);
        await db.SaveChangesAsync();

        Assert.Contains("already", await MandateGate.ProblemForAsync(db, new Loan { Status = LoanStatus.Approved, MandateId = m.Id }));
    }

    [Theory]
    [InlineData("6", MandateStatus.Authenticated)]
    [InlineData("5", MandateStatus.Rejected)]
    [InlineData("3", MandateStatus.Expired)]
    [InlineData("2", null)]
    [InlineData("5,2", null)]   // declined, then sent again: still open
    [InlineData("", null)]
    public void NetcashsAnswer_DecidesTheMandate(string statuses, MandateStatus? expected) =>
        Assert.Equal(expected, EMandateChecker.Decide(statuses.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    [Theory]
    [InlineData("Accepted", MandateStatus.Authenticated)]
    [InlineData("Rejected", MandateStatus.Rejected)]
    [InlineData("Cancelled", MandateStatus.Cancelled)]
    [InlineData("Pending", MandateStatus.AwaitingDebtorAuthentication)]
    public void NetcashsDebiCheckStatus_MapsOrLeavesAlone(string status, MandateStatus expected) =>
        Assert.Equal(expected, EMandateChecker.DecideDebiCheck(status, MandateStatus.AwaitingDebtorAuthentication));

    [Fact]
    public void ANetcashErrorCode_IsAFailure_NotASilentEmptyAnswer()
    {
        const string xml = @"<s:Envelope xmlns:s=""http://schemas.xmlsoap.org/soap/envelope/""><s:Body><DebiCheckAuthenticateResponse xmlns=""http://tempuri.org/""><DebiCheckAuthenticateResult xmlns:a=""http://schemas.datacontract.org/2004/07/NC.DG.TMS.C.WCF.NIWS""><a:ErrorCode>200</a:ErrorCode></DebiCheckAuthenticateResult></DebiCheckAuthenticateResponse></s:Body></s:Envelope>";
        var r = AMPay.Infrastructure.Netcash.LiveNetcashDebiCheckService.ParseAuthenticate(xml);
        Assert.False(r.Success);
        Assert.Equal("200", r.Code);
        Assert.Contains("code 200", r.Message);
    }

    [Fact]
    public async Task DebiCheck_WaitsForTheSignedEMandate_ThenTakesOverTheLoan()
    {
        await using var db = Db();
        var tenant = Guid.NewGuid();
        var eMandate = new DebiCheckMandate { TenantId = tenant, AccountReference = "ALBLN000020", MandateType = MandateType.NetcashEMandate, Status = MandateStatus.AwaitingDebtorAuthentication };
        var loan = new Loan { TenantId = tenant, LoanNumber = "LN-000020", Status = LoanStatus.Approved, MandateId = eMandate.Id };
        db.Mandates.Add(eMandate);
        db.Loans.Add(loan);
        db.CreditQuotes.Add(new CreditQuote { LoanId = loan.Id, Status = QuoteStatus.Accepted });
        db.LoanContracts.Add(new LoanContract { LoanId = loan.Id, Status = ContractStatus.Signed });
        await db.SaveChangesAsync();

        Assert.Contains("eMandate first", await MandateGate.DebiCheckProblemAsync(db, loan));

        eMandate.Status = MandateStatus.Authenticated;
        await db.SaveChangesAsync();
        Assert.Null(await MandateGate.DebiCheckProblemAsync(db, loan));

        var debiCheck = new DebiCheckMandate { TenantId = tenant, AccountReference = "ALBLN000020", MandateType = MandateType.DebiCheckTt1RealTime, Status = MandateStatus.SubmittedToBank };
        db.Mandates.Add(debiCheck);
        await db.SaveChangesAsync();
        Assert.Contains("already with the client's bank", await MandateGate.DebiCheckProblemAsync(db, loan));
        Assert.Null(await MandateGate.LinkDebiCheckAsync(db, debiCheck));   // not approved yet: the eMandate keeps collecting

        debiCheck.Status = MandateStatus.Authenticated;
        var moved = await MandateGate.LinkDebiCheckAsync(db, debiCheck);
        await db.SaveChangesAsync();

        Assert.Equal(loan.Id, moved!.Id);
        Assert.Equal(debiCheck.Id, (await db.Loans.FindAsync(loan.Id))!.MandateId);
        Assert.Contains("already collected by an approved DebiCheck", await MandateGate.DebiCheckProblemAsync(db, (await db.Loans.FindAsync(loan.Id))!));
    }

    private static AppDbContext Db() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"gate-{Guid.NewGuid()}").Options);
}
