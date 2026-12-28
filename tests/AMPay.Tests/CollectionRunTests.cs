using AMPay.Domain.Enums;
using AMPay.Infrastructure.Netcash;
using AMPay.Web.Services;

namespace AMPay.Tests;

/// <summary>Debit runs: the two Netcash files, the load report, and the submission deadline.</summary>
public class CollectionRunTests
{
    private static readonly DateTime Day = new(2026, 12, 28);

    private static CollectionLine Line(string reference, decimal amount, string? mandateRef = "NC0000021") =>
        new(reference, amount, mandateRef, 5, "Bonginkosi Chibi & Co", "B J Chibi, Esq.", BankAccountType.Savings, "632005", "4060-0000-04");

    [Fact]
    public void TheDebiCheckRun_IsReferenceAmountTrackingAndMandate_InCents()
    {
        var file = CollectionFile.DebiCheck("SK", "VK", "AMPay DC 20261228", Day, new[] { Line("ALB-LN000010", 1_228.68m), Line("ALBLN000011", 651.08m) });
        var lines = file.TrimEnd('\n').Split('\n');

        Assert.Equal("H\tSK\t1\tDebiCheck\tAMPay DC 20261228\t20261228\tVK", lines[0]);
        Assert.Equal("K\t101\t162\t232\t249", lines[1]);
        Assert.Equal("T\tALBLN000010\t122868\t5\tNC0000021", lines[2]);
        Assert.Equal("F\t2\t187976\t9999", lines[^1]);
    }

    [Fact]
    public void TheDebitOrderRun_CarriesTheBankAccount_InNetcashsOwnShape()
    {
        var file = CollectionFile.DebitOrder("SK", "VK", "AMPay DO 20261228", Day, new[] { Line("ALBLN000012", 500m, null) });
        var lines = file.TrimEnd('\n').Split('\n');

        Assert.Equal("H\tSK\t1\tTwoDay\tAMPay DO 20261228\t20261228\tVK", lines[0]);
        Assert.Equal("K\t101\t102\t131\t132\t133\t134\t135\t136\t162", lines[1]);
        // Name cut to 20 and 15 characters, & and , dropped; savings is 2; branch 6 digits; account digits only.
        Assert.Equal("T\tALBLN000012\tBonginkosi Chibi  Co\t1\tB J Chibi Esq.\t2\t632005\t0\t4060000004\t50000", lines[2]);
        Assert.Equal("F\t1\t50000\t9999", lines[^1]);
    }

    [Fact]
    public void TheLoadReport_GivesTheResultAndTheRefusedLines()
    {
        var report = CollectionFile.ParseLoadReport(
            "###BEGIN\tAMPay DC 20261228\tSUCCESSFUL WITH ERRORS\t01:59 PM\tR1.00\t20261228\nALBLN000011\tLine :2\tMandate reference invalid\n###END\t01:59 PM\n");

        Assert.Equal("SUCCESSFUL WITH ERRORS", report.Result);
        var (reference, message) = Assert.Single(report.Errors);
        Assert.Equal("ALBLN000011", reference);
        Assert.Equal("Mandate reference invalid", message);
    }

    [Theory]
    [InlineData("2026-12-14", "2026-12-17")]   // Monday: Wednesday the 16th is Reconciliation Day, so Thursday
    [InlineData("2026-12-18", "2026-12-22")]   // Friday: Tuesday after the weekend
    [InlineData("2026-12-23", "2026-12-28")]   // Christmas, Day of Goodwill and the weekend are skipped
    public void TheEarliestActionDate_LeavesTwoBusinessDays(string today, string earliest) =>
        Assert.Equal(DateTime.Parse(earliest), CollectionRunService.EarliestActionDate(DateTime.Parse(today)));
}
