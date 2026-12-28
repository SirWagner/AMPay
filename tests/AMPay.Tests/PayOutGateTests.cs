using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Web.Services;
using Xunit;

namespace AMPay.Tests;

/// <summary>Pay-out waits for the client's bank to approve the DebiCheck; anything else is a manager's exception.</summary>
public class PayOutGateTests
{
    private static DebiCheckMandate M(MandateType type, MandateStatus status) =>
        new() { MandateType = type, Status = status, AccountReference = "ALBLN000001" };

    private static readonly MandateType DebiCheck =
        Enum.GetValues<MandateType>().First(t => t != MandateType.NetcashEMandate);

    [Fact]
    public void Approved_debicheck_allows_pay_out() =>
        Assert.Null(MandateGate.PayOutProblem(M(DebiCheck, MandateStatus.Authenticated), null));

    [Fact]
    public void No_mandate_blocks_pay_out() =>
        Assert.NotNull(MandateGate.PayOutProblem(null, null));

    [Fact]
    public void Signed_emandate_alone_blocks_pay_out() =>
        Assert.Contains("eMandate is signed",
            MandateGate.PayOutProblem(M(MandateType.NetcashEMandate, MandateStatus.Authenticated), null));

    [Fact]
    public void Debicheck_waiting_at_bank_blocks_pay_out() =>
        Assert.Contains("waiting at the client's bank",
            MandateGate.PayOutProblem(M(MandateType.NetcashEMandate, MandateStatus.Authenticated),
                M(DebiCheck, MandateStatus.AwaitingDebtorAuthentication)));

    [Theory]
    [InlineData(MandateStatus.Rejected)]
    [InlineData(MandateStatus.AwaitingDebtorAuthentication)]
    [InlineData(MandateStatus.Expired)]
    public void Unapproved_debicheck_blocks_pay_out(MandateStatus status) =>
        Assert.NotNull(MandateGate.PayOutProblem(M(DebiCheck, status), null));

    [Theory]
    [InlineData(null, true)]
    [InlineData("short", true)]
    [InlineData("Client pays by EFT, approved by credit manager", false)]
    public void Exception_needs_reason_and_acknowledgement(string? reason, bool acknowledged) =>
        Assert.NotNull(MandateGate.ExceptionProblem(reason, acknowledged));

    [Fact]
    public void Complete_exception_is_accepted() =>
        Assert.Null(MandateGate.ExceptionProblem("Client pays by EFT, approved by credit manager", true));

    [Fact]
    public void Overlong_reason_is_refused() =>
        Assert.NotNull(MandateGate.ExceptionProblem(new string('x', 501), true));
}
