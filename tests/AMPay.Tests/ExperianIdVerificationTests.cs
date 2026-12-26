using System.Net;
using System.Text;
using AMPay.Domain.Entities;
using AMPay.Infrastructure.Experian;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AMPay.Tests;

public class ExperianIdVerificationTests
{
    // A made-up but valid SA ID number (Luhn check digit), as in Experian's own examples.
    private const string Id = "8406165999187";

    private sealed class Reply(HttpStatusCode status, string json) : HttpMessageHandler
    {
        public string? Sent;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static ExperianIdVerificationClient Client(HttpMessageHandler handler, bool live = true) =>
        new(Options.Create(new ExperianOptions
        {
            Username = "user", Password = "pass", IdVerificationLive = true,
            IdVerificationUrl = live ? "https://apis.experian.co.za:9443/IDVService/RequestIDVInfo"
                                     : "https://apis-uat.experian.co.za:9443/IDVService/RequestIDVInfo"
        }), NullLogger<ExperianIdVerificationClient>.Instance, handler);

    private static string Block(string inner) =>
        "{\"response_status\":\"Success\",\"error_code\":null,\"error_description\":null,\"return_data\":{\"transaction_id\":\"1074424\"," +
        "\"id_verification_data_block\":{" + inner + "}}}";

    [Fact]
    public async Task ALivingPersonWithTheSameSurname_IsConfirmed_AndNoPhotoIsAskedFor()
    {
        var handler = new Reply(HttpStatusCode.OK, Block("\"name\":\"Bruce\",\"surname\":\"Wayne\",\"deceased\":false,\"idn_blocked\":false,\"error\":null"));
        var answer = await Client(handler).VerifyAsync(Id, "wayne");

        Assert.Equal(VerificationResult.Confirmed, answer.Result);
        Assert.False(answer.Simulated);
        Assert.Equal("1074424", answer.Reference);
        Assert.Contains("\"want_photo\":\"N\"", handler.Sent);
        Assert.Contains("\"identity_type\":\"SID\"", handler.Sent);
    }

    [Fact]
    public async Task ADeceasedPerson_Fails_WithTheDate()
    {
        var answer = await Client(new Reply(HttpStatusCode.OK,
            Block("\"surname\":\"Wayne\",\"deceased\":true,\"date_of_deceased\":\"2024-02-01\",\"error\":null"))).VerifyAsync(Id, "Wayne");

        Assert.Equal(VerificationResult.Failed, answer.Result);
        Assert.Contains("deceased on 2024-02-01", answer.Detail);
    }

    [Fact]
    public async Task ADifferentSurname_IsNotConfirmed()
    {
        var answer = await Client(new Reply(HttpStatusCode.OK,
            Block("\"surname\":\"Kent\",\"deceased\":false,\"error\":null"))).VerifyAsync(Id, "Wayne");

        Assert.Equal(VerificationResult.Inconclusive, answer.Result);
        Assert.Contains("Kent", answer.Detail);
    }

    [Fact]
    public async Task NotOnThePopulationRegister_Fails_ButHomeAffairsDown_IsInconclusive()
    {
        var notFound = await Client(new Reply(HttpStatusCode.OK, Block("\"deceased\":false,\"error\":800"))).VerifyAsync(Id, "Wayne");
        var down = await Client(new Reply(HttpStatusCode.OK, Block("\"deceased\":false,\"error\":7002"))).VerifyAsync(Id, "Wayne");

        Assert.Equal(VerificationResult.Failed, notFound.Result);
        Assert.Equal(VerificationResult.Inconclusive, down.Result);
    }

    [Fact]
    public async Task AnAccountNotSwitchedOn_SaysSo()
    {
        var answer = await Client(new Reply(HttpStatusCode.OK,
            "{\"response_status\":\"Failure\",\"error_code\":\"IMS_608\",\"error_description\":\"Branch not switched on\"}")).VerifyAsync(Id, "Wayne");

        Assert.Equal(VerificationResult.Inconclusive, answer.Result);
        Assert.Contains("not switched on", answer.Detail);
    }

    [Fact]
    public async Task TheUatEmulator_IsMarkedSimulated()
    {
        var answer = await Client(new Reply(HttpStatusCode.OK,
            Block("\"name\":\"Emulator\",\"surname\":\"Default\",\"deceased\":false,\"error\":null")), live: false).VerifyAsync(Id, "Wayne");

        Assert.Equal(VerificationResult.Confirmed, answer.Result);
        Assert.True(answer.Simulated);
        Assert.Contains("emulator", answer.Detail);
    }

    [Fact]
    public async Task AnInvalidIdNumber_IsNotSent()
    {
        var handler = new Reply(HttpStatusCode.OK, "{}");
        var answer = await Client(handler).VerifyAsync("1234567890123", "Wayne");

        Assert.Equal(VerificationResult.Inconclusive, answer.Result);
        Assert.Null(handler.Sent);
    }
}
