using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Domain.Reporting;
using AMPay.Domain.Documents;
using AMPay.Infrastructure.Contracts;
using AMPay.Infrastructure.Credit;
using AMPay.Infrastructure.Data;
using AMPay.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AMPay.Tests;

public class SettlementTests
{
    // ------------------------------------------------------------ calculation

    /// <summary>R 3,000 lent, R 450 capitalised fee, three months of R 100 interest, R 69 fee incl. VAT.</summary>
    private static (Loan Loan, List<LoanScheduleEntry> Schedule) ThreeMonthLoan()
    {
        var loan = new Loan
        {
            LoanNumber = "LN-T", Principal = 3_000m, CapitalisedAmount = 3_450m, Status = LoanStatus.Disbursed,
            DisbursedUtc = Sast.StartUtc(new DateTime(2026, 1, 1)), MonthlyInterestRate = 0.03m
        };
        var schedule = Enumerable.Range(1, 3).Select(n => new LoanScheduleEntry
        {
            LoanId = loan.Id, InstalmentNumber = n, DueDate = new DateTime(2026, 1, 31).AddMonths(n - 1),
            CapitalPortion = 1_150m, InterestPortion = 100m, ServiceFee = 60m, VatPortion = 9m,
            InstalmentTotal = 1_319m
        }).ToList();
        return (loan, schedule);
    }

    [Fact]
    public void SettlingInMonthOne_ChargesNoInterestOrFeesForLaterMonths()
    {
        var (loan, schedule) = ThreeMonthLoan();
        // 1 Jan to 31 Jan is 30 days; settling on 16 Jan uses 15 of them.
        var r = SettlementCalculator.Calculate(loan, schedule, Array.Empty<LoanCollection>(), new DateTime(2026, 1, 16));

        Assert.Equal(3_000m, r.AmountLent);
        Assert.Equal(450m, r.FeesLevied);          // the capitalised initiation fee; no instalment posted yet
        Assert.Equal(0m, r.InterestAccrued);
        Assert.Equal(3_450m, r.OutstandingBalance);
        Assert.Equal(50m, r.ChargeableInterest);   // half of month one's R 100
        Assert.Equal(69m, r.ChargeableFees);       // month one's fee and VAT
        Assert.Equal(3_569m, r.SettlementAmount);  // far below the R 3,957 schedule total
    }

    [Fact]
    public void SettlingAfterPayments_SubtractsThem_AndKeepsPostedCharges()
    {
        var (loan, schedule) = ThreeMonthLoan();
        var paid = new[] { new LoanCollection { Amount = 1_319m, Status = CollectionStatus.Successful } };
        var r = SettlementCalculator.Calculate(loan, schedule, paid, new DateTime(2026, 2, 14));

        Assert.Equal(100m, r.InterestAccrued);
        Assert.Equal(450m + 69m, r.FeesLevied);
        Assert.Equal(3_000m + 519m + 100m - 1_319m, r.OutstandingBalance);   // 2,300
        Assert.Equal(50m, r.ChargeableInterest);  // 31 Jan to 28 Feb is 28 days, 14 used
        Assert.Equal(2_300m + 50m + 69m, r.SettlementAmount);
    }

    [Fact]
    public void ApplyingTheSettlement_MakesTheScheduleOweExactlyTheSettlementAmount()
    {
        var (loan, schedule) = ThreeMonthLoan();
        var date = new DateTime(2026, 1, 16);
        var r = SettlementCalculator.Calculate(loan, schedule, Array.Empty<LoanCollection>(), date);

        SettlementCalculator.ApplyToSchedule(loan, schedule, date);

        Assert.Equal(r.SettlementAmount, schedule.Sum(e => e.InstalmentTotal));
        Assert.All(schedule.Skip(1), e => Assert.Equal(e.CapitalPortion, e.InstalmentTotal));
    }

    [Fact]
    public void Expiry_IsFiveBusinessDays_SkippingWeekendsAndPublicHolidays()
    {
        // Thu 24 Dec 2026: Christmas, Day of Goodwill, the weekend and New Year's Day do not count.
        var expires = SettlementCalculator.ExpiresOn(new DateTime(2026, 12, 24), new DateTime(2026, 12, 24));
        Assert.Equal(new DateTime(2027, 1, 4), expires);

        // A settlement date chosen later than that is honoured until that date.
        Assert.Equal(new DateTime(2027, 1, 20), SettlementCalculator.ExpiresOn(new DateTime(2026, 12, 24), new DateTime(2027, 1, 20)));
    }

    // ------------------------------------------------------------ issue, accept, pay

    private const string IdNumber = "8501015800085";

    private static async Task<(AppDbContext Db, SettlementService Svc, Loan Loan, Sender Sent)> ArrangeAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"settle-{Guid.NewGuid()}").Options);
        var tenant = new Tenant { Name = "Albatross Money (Pty) Ltd", TradingName = "Albatross Money", NcrNumber = "NCRCP9166", ContactNumber = "011 894 1087" };
        var client = new Client { TenantId = tenant.Id, ClientNumber = "CL-1", FirstName = "Thabo", Surname = "Mokoena", IdNumber = IdNumber };
        client.Addresses.Add(new ClientAddress { AddressType = AddressType.Physical, Line1 = "1 Street", EmailAddress = "thabo@example.test" });

        var today = Sast.DateOf(DateTime.UtcNow);
        var loan = new Loan
        {
            TenantId = tenant.Id, ClientId = client.Id, CreditPackageId = Guid.NewGuid(), LoanNumber = "LN-000777",
            Status = LoanStatus.Disbursed, Principal = 3_000m, CapitalisedAmount = 3_450m, MonthlyInterestRate = 0.03m,
            DisbursedUtc = Sast.StartUtc(today.AddDays(-10))
        };
        for (var n = 1; n <= 3; n++)
            db.LoanScheduleEntries.Add(new LoanScheduleEntry
            {
                LoanId = loan.Id, InstalmentNumber = n, DueDate = today.AddDays(20).AddMonths(n - 1),
                CapitalPortion = 1_150m, InterestPortion = 100m, ServiceFee = 60m, VatPortion = 9m, InstalmentTotal = 1_319m
            });
        db.Tenants.Add(tenant);
        db.Clients.Add(client);
        db.Loans.Add(loan);
        await db.SaveChangesAsync();

        var sent = new Sender();
        var contracts = new ContractService(db,
            new AffordabilityService(Microsoft.Extensions.Options.Options.Create(new AffordabilityNorms())),
            new MigraDocContractRenderer(), sent, new NoDocuments(), NullLogger<ContractService>.Instance);
        return (db, new SettlementService(db, sent, contracts, NullLogger<SettlementService>.Instance), loan, sent);
    }

    [Fact]
    public async Task Issuing_LocksTheAmount_AndEmailsThePdfWithTheLink()
    {
        var (db, svc, loan, sent) = await ArrangeAsync();

        var outcome = await svc.IssueAsync(loan.Id, null, SettlementRequestedVia.Staff, "u", "https://ampay.test");

        Assert.True(outcome.Emailed);
        Assert.StartsWith("https://ampay.test/s/", outcome.Link);
        Assert.Equal("LN-000777/S1", outcome.Quote.Reference);
        Assert.True(outcome.Quote.SettlementAmount is > 3_450m and < 3_957m);
        var mail = Assert.Single(sent.Messages);
        Assert.Contains(outcome.Link, mail.Body);
        var pdf = Assert.Single(mail.Attachments!);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf.Content, 0, 4));

        // The Pay Now checkout is for exactly that amount.
        var pay = await db.PayNowTransactions.SingleAsync();
        Assert.Equal(outcome.Quote.SettlementAmount, pay.Amount);

        // A second statement replaces the first.
        var again = await svc.IssueAsync(loan.Id, null, SettlementRequestedVia.Portal, null, "https://ampay.test");
        Assert.Equal(SettlementQuoteStatus.Cancelled, (await db.SettlementQuotes.SingleAsync(q => q.Issue == 1)).Status);
        Assert.Equal("LN-000777/S2", again.Quote.Reference);
    }

    [Fact]
    public async Task Accepting_NeedsTheRightIdNumber()
    {
        var (_, svc, loan, sent) = await ArrangeAsync();
        var outcome = await svc.IssueAsync(loan.Id, null, SettlementRequestedVia.Staff, "u", "https://ampay.test");
        var token = outcome.Link[(outcome.Link.LastIndexOf('/') + 1)..];
        var quote = (await svc.FindByTokenAsync(token))!;

        await Assert.ThrowsAsync<ContractException>(() => svc.AcceptOnlineAsync(quote, "Thabo Mokoena", "9001015800087", true, null, null));
        Assert.Equal(1, quote.FailedAttempts);

        await svc.AcceptOnlineAsync(quote, "Thabo Mokoena", IdNumber, true, "1.2.3.4", null);
        Assert.NotNull(quote.AcceptedUtc);
        Assert.Equal(2, sent.Messages.Count); // the statement, then the accepted copy
    }

    [Fact]
    public async Task PayingTheSettlementAmountInTime_SettlesTheLoan()
    {
        var (db, svc, loan, _) = await ArrangeAsync();
        var quote = (await svc.IssueAsync(loan.Id, null, SettlementRequestedVia.Staff, "u", "https://ampay.test")).Quote;

        var ledger = new LoanLedgerService(db, NullLogger<LoanLedgerService>.Instance);
        var tracked = await db.Loans.FirstAsync(l => l.Id == loan.Id);
        var error = await ledger.RecordPaymentAsync(tracked, CollectionChannel.Manual, quote.SettlementAmount, DateTime.UtcNow, "ref", null, "u");

        Assert.Null(error);
        Assert.Equal(LoanStatus.Settled, tracked.Status);
        Assert.Equal(SettlementQuoteStatus.Paid, quote.Status);
        Assert.Null(quote.RefundDue);
    }

    [Fact]
    public async Task PayingLess_LeavesTheLoanOpen()
    {
        var (db, svc, loan, _) = await ArrangeAsync();
        var quote = (await svc.IssueAsync(loan.Id, null, SettlementRequestedVia.Staff, "u", "https://ampay.test")).Quote;

        var ledger = new LoanLedgerService(db, NullLogger<LoanLedgerService>.Instance);
        var tracked = await db.Loans.FirstAsync(l => l.Id == loan.Id);
        Assert.Null(await ledger.RecordPaymentAsync(tracked, CollectionChannel.Manual, quote.OutstandingBalance - 500m, DateTime.UtcNow, "ref", null, "u"));

        Assert.Equal(LoanStatus.Disbursed, tracked.Status);
        Assert.Equal(SettlementQuoteStatus.Issued, quote.Status);
    }

    private sealed class NoDocuments : IDocumentStore
    {
        public Task<StoredDocument> SaveAsync(Guid tenantId, Guid clientId, string fileName, Stream content, CancellationToken ct = default) =>
            Task.FromResult(new StoredDocument(fileName, "", 0));
        public Task<Stream?> OpenAsync(string storagePath, CancellationToken ct = default) => Task.FromResult<Stream?>(null);
        public Task DeleteAsync(string storagePath, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Sender : IMessageSender
    {
        public List<OutgoingMessage> Messages { get; } = new();
        public bool IsStubbed => false;
        public Task<SendResult> SendAsync(OutgoingMessage message, CancellationToken ct = default)
        {
            Messages.Add(message);
            return Task.FromResult(new SendResult(true, MessageStatus.Sent));
        }
    }
}
