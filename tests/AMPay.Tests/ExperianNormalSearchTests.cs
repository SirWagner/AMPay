using System.IO.Compression;
using System.Text;
using AMPay.Domain.Netcash;
using AMPay.Infrastructure.Experian;

namespace AMPay.Tests;

/// <summary>Experian Normal Search V2 (spec 2.20): the enquiry, the zipped report and its errors.</summary>
public class ExperianNormalSearchTests
{
    private static readonly ExperianOptions Options = new() { Live = true, Username = "user", Password = "pass" };

    private static CreditCheckRequest Request(CreditCheckSubject? subject = null, int reason = CreditCheckReasons.CreditApplication) =>
        new("0005", "8209145250087", "Doe-Smith", "John", CreditBureau.Experian, reason,
            subject ?? new CreditCheckSubject('M', new DateTime(1982, 9, 14), "Peter James", "10 Mars Street", "Techno Park",
                "Stellenbosch", "Western Cape", "7600", "081 736 6447"));

    [Fact]
    public void TheEnquiry_CarriesWhatTheSpecRequires()
    {
        var c = ExperianNormalSearchClient.BuildRequest(Request(), Options)["searchCriteria"]!;

        Assert.Equal("8209145250087", (string?)c["identity_number"]);
        Assert.Equal("Doe-Smith", (string?)c["surname"]);
        Assert.Equal("Peter", (string?)c["forename2"]);
        Assert.Equal("19820914", (string?)c["dateOfBirth"]);
        Assert.Equal("M", (string?)c["gender"]);
        Assert.Equal("7600", (string?)c["postalCode"]);
        Assert.Equal("817366447", (string?)c["cellTelNo"]);          // no leading 0, as in Experian's example
        Assert.Equal("Y", (string?)c["clientConsent"]);
        Assert.Equal("Y", (string?)c["runCompuScore"]);
        Assert.Equal("JPDF2", (string?)c["resultType"]);
        Assert.Equal("12", (string?)c["enqPurpose"]);                // credit assessment
    }

    [Theory]
    [InlineData(CreditCheckReasons.CreditApplication, 12)]
    [InlineData(CreditCheckReasons.CreditLimitManagement, 16)]
    [InlineData(CreditCheckReasons.FinancialMeansAssessment, 11)]
    public void OurReason_MapsToExperiansPurpose(int reason, int purpose) =>
        Assert.Equal(purpose, ExperianNormalSearchClient.EnquiryPurpose(reason));

    [Fact]
    public void AMissingAddressOrGender_IsCaughtBeforeABillableCall()
    {
        Assert.Contains("gender", ExperianNormalSearchClient.Problem(Request(new CreditCheckSubject(null, DateTime.Today, null, "1 A St", "Town", null, null, "1234", null))));
        Assert.Contains("address", ExperianNormalSearchClient.Problem(Request(new CreditCheckSubject('F', DateTime.Today, null, "", "Town", null, null, "1234", null))));
        Assert.Contains("postal", ExperianNormalSearchClient.Problem(Request(new CreditCheckSubject('F', DateTime.Today, null, "1 A St", "Town", null, null, "", null))));
        Assert.Null(ExperianNormalSearchClient.Problem(Request()));
    }

    [Fact]
    public void AZippedReport_GivesThePdfAndTheCompuscore()
    {
        var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "Enq_8209145250087_1_.pdf", "%PDF-1.4 report");
            Write(archive, "Enq_8209145250087_1_.json", "{\"Consumer\":{\"Compuscore\":{\"COMPUSCORE\":\"612\",\"RiskCategory\":\"Medium\"}}}");
        }
        var json = $"{{\"transactionCompleted\":true,\"errorCode\":\"\",\"errorString\":\"\",\"retData\":\"{Convert.ToBase64String(zip.ToArray())}\"}}";

        var reply = ExperianNormalSearchClient.ParseReply(json);

        Assert.NotNull(reply.Report);
        Assert.Equal("%PDF-1.4 report", Encoding.ASCII.GetString(reply.Report!.Pdf!));
        Assert.Equal(612, reply.Report.Score);
    }

    [Fact]
    public void AnError_IsReportedInPlainWords()
    {
        var reply = ExperianNormalSearchClient.ParseReply("{\"pTransactionCompleted\":false,\"errorCode\":\"-103\",\"errorString\":\"Username, Password or Subscriber code invalid.\",\"retData\":null}");

        Assert.Null(reply.Report);
        Assert.Equal("-103", reply.ErrorCode);
        Assert.Contains("refused the username or password", ExperianNormalSearchClient.ErrorText(reply.ErrorCode, reply.Error));
    }

    [Theory]
    [InlineData("<CompuScore>  598 </CompuScore>", 598)]
    [InlineData("{\"score\": 701}", 701)]
    [InlineData("<Report><Name>x</Name></Report>", null)]
    public void TheScore_IsFoundInXmlOrJson(string text, int? score) =>
        Assert.Equal(score, ExperianNormalSearchClient.FindScore(text));

    [Fact]
    public async Task WithoutExperianSetUp_EnquiriesGoTheOldWay()
    {
        var inner = new Recorder();
        var routed = new RoutingCreditBureauClient(inner, experian: null);

        await routed.SubmitAsync(Request());

        Assert.Equal(1, inner.Calls);
    }

    private static void Write(ZipArchive a, string name, string content)
    {
        using var s = a.CreateEntry(name).Open();
        s.Write(Encoding.UTF8.GetBytes(content));
    }

    private sealed class Recorder : ICreditBureauClient
    {
        public int Calls;
        public Task<NetcashResult<string>> SubmitAsync(CreditCheckRequest request, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(NetcashResult<string>.Ok("T"));
        }
        public Task<NetcashResult<byte[]>> FetchReportAsync(string fileToken, CancellationToken ct = default) =>
            Task.FromResult(NetcashResult<byte[]>.Ok(Array.Empty<byte>()));
    }
}

public class ExperianLiveShapeTests
{
    [Fact]
    public void TheLiveService_PrefixesItsFieldsWithP_AndTheScoreIsInEnqCcCompuScore()
    {
        var json = "{\"COMPUSCORE\":\"1\",\"EnqCC_CompuSCORE\":[{\"RISK_TYPE\":\"MINIMUM RISK\",\"SCORE\":\"673\",\"SCORE_TYPE\":\"SU\"},{\"SCORE\":\"0\",\"SCORE_TYPE\":\"FPFS\"}]}";
        Assert.Equal(673, AMPay.Infrastructure.Experian.ExperianNormalSearchClient.FindScore(json));

        var reply = AMPay.Infrastructure.Experian.ExperianNormalSearchClient.ParseReply(
            "{\"pTransactionCompleted\":false,\"pErrorCode\":\"103\",\"pErrorString\":\"bad login\"}");
        Assert.Null(reply.Report);
        Assert.Equal("103", reply.ErrorCode);
    }
}
