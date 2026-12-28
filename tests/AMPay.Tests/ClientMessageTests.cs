using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Infrastructure.Data;
using AMPay.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AMPay.Tests;

/// <summary>The LoanFlow client messages: texts, sending hours, holds, and the queue.</summary>
public class ClientMessageTests
{
    // ---------------------------------------------------------------- texts

    [Fact]
    public void Every_message_in_the_document_is_there()
    {
        var codes = MessageTemplateDefaults.All.Select(d => d.Code).ToList();
        foreach (var c in new[] { "A1", "A2", "A3", "A4", "A5", "B1", "B2", "B3", "B4", "C1", "C2", "C3", "C4", "C5", "C6", "C7",
                     "D1", "D2", "D3", "D4", "D5", "D6", "L1", "L2", "L3", "L4", "L5", "L6", "L7", "L8", "L9", "L10", "L11" })
            Assert.Contains(c, codes);
        Assert.Equal(codes.Count, codes.Distinct().Count());
    }

    [Fact]
    public void The_default_and_bureau_notices_are_letters_only()
    {
        Assert.All(MessageTemplateDefaults.All.Where(d => d.Code is "L4" or "L5"), d => Assert.Equal(MessageChannel.Letter, d.Channel));
    }

    [Fact]
    public void Birthday_and_milestone_messages_offer_no_loan()
    {
        foreach (var d in MessageTemplateDefaults.All.Where(d => MessageTemplateDefaults.Milestone.Contains(d.Code)))
        {
            Assert.DoesNotContain("loan", d.Body.Replace("first loan", "").Replace("repaid", ""), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("offer", d.Body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void An_empty_field_is_reported_and_left_unfilled()
    {
        var (text, missing) = MessageFields.Fill("Hi {FirstName}, call {LenderPhone}", new Dictionary<string, string?> { ["FirstName"] = "Thandi", ["LenderPhone"] = " " });
        Assert.Equal("Hi Thandi, call {LenderPhone}", text);
        Assert.Equal(new[] { "LenderPhone" }, missing);
    }

    [Theory]
    [InlineData(160, 1)]
    [InlineData(161, 2)]
    [InlineData(306, 2)]
    [InlineData(307, 3)]
    public void Sms_parts_follow_the_160_and_153_character_rule(int length, int parts) =>
        Assert.Equal(parts, MessageFields.SmsParts(new string('a', length)));

    [Fact]
    public void A_curly_quote_makes_the_sms_unicode() =>
        Assert.Equal(2, MessageFields.SmsParts(new string('a', 70) + "\u2019"));

    // ---------------------------------------------------------------- sending hours

    [Theory]
    [InlineData("2027-03-03 07:59", false)] // Wednesday before 08:00
    [InlineData("2027-03-03 08:00", true)]
    [InlineData("2027-03-03 18:59", true)]
    [InlineData("2027-03-03 19:00", false)]
    [InlineData("2027-03-06 08:30", false)] // Saturday before 09:00
    [InlineData("2027-03-06 12:59", true)]
    [InlineData("2027-03-06 13:00", false)]
    [InlineData("2027-03-07 10:00", false)] // Sunday
    [InlineData("2027-03-22 10:00", false)] // Human Rights Day (observed Monday)
    public void Payment_messages_keep_to_the_sending_hours(string when, bool allowed) =>
        Assert.Equal(allowed, MessageRules.MaySendAt("C1", DateTime.Parse(when)));

    [Fact]
    public void A_birthday_may_go_on_a_Sunday_and_the_signing_code_at_any_time()
    {
        Assert.True(MessageRules.MaySendAt("D1", DateTime.Parse("2027-03-07 10:00")));
        Assert.False(MessageRules.MaySendAt("D1", DateTime.Parse("2027-03-07 14:00")));
        Assert.True(MessageRules.MaySendAt("A3", DateTime.Parse("2027-03-07 23:30")));
    }

    [Fact]
    public void After_hours_waits_for_the_next_morning() =>
        Assert.Equal(DateTime.Parse("2027-03-04 08:00"), MessageRules.NextSendTime("B1", DateTime.Parse("2027-03-03 19:10")));

    [Fact]
    public void Holds_stop_payment_messages_but_not_birthdays()
    {
        Assert.True(MessageRules.StoppedByHold("C3", CollectionHold.DebtReview));
        Assert.True(MessageRules.StoppedByHold("B1", CollectionHold.Dispute));
        Assert.False(MessageRules.StoppedByHold("D1", CollectionHold.Dispute));
        Assert.False(MessageRules.StoppedByHold("C3", CollectionHold.None));
    }

    [Fact]
    public void Legal_action_waits_for_both_20_and_10_business_days()
    {
        // Default 1 March 2027; notice delivered 26 March. 10 business days after delivery is later.
        var day = MessageRules.EarliestLegalAction(new DateTime(2027, 3, 1), new DateTime(2027, 3, 26));
        Assert.True(day >= AMPay.Domain.Reporting.SaPublicHolidays.AddBusinessDays(new DateTime(2027, 3, 1), 20));
        Assert.Equal(AMPay.Domain.Reporting.SaPublicHolidays.AddBusinessDays(new DateTime(2027, 3, 26), 10), day);
        Assert.Null(MessageRules.EarliestLegalAction(new DateTime(2027, 3, 1), null));
    }

    // ---------------------------------------------------------------- the queue

    private static (AppDbContext Db, Tenant Tenant, Client Client) Setup(bool letterDetails = true)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"msg-{Guid.NewGuid()}").Options);
        var tenant = new Tenant
        {
            Name = "Test Lender (Pty) Ltd", TradingName = "Test Lender", NcrNumber = "NCRCP0000", ContactNumber = "010 000 0000",
            ContactEmail = "hello@lender.test", SignatoryName = letterDetails ? "A Manager" : null, SignatoryTitle = "Manager",
            BankDetailsForLetters = "Test Bank 000000"
        };
        var client = new Client { TenantId = tenant.Id, FirstName = "Thandi", Surname = "Test", IdNumber = "0000000000000" };
        client.Addresses.Add(new ClientAddress { ClientId = client.Id, AddressType = AddressType.Physical, MobileNumber = "0820000000", EmailAddress = "thandi@client.test", Line1 = "1 Test Street", City = "Testville" });
        db.Tenants.Add(tenant);
        db.Clients.Add(client);
        db.MessageTemplates.AddRange(MessageTemplateDefaults.For(tenant.Id));
        db.SaveChanges();
        return (db, tenant, client);
    }

    private static ClientMessageService Service(AppDbContext db, IMessageSender? sender = null) =>
        new(db, sender ?? new Recorder(), NullLogger<ClientMessageService>.Instance);

    [Fact]
    public async Task A_birthday_sms_is_scheduled_with_the_fields_filled_in()
    {
        var (db, _, client) = Setup();
        var m = await Service(db).QueueAsync(client.Id, null, "D1", "D1:test");
        Assert.NotNull(m);
        Assert.Equal(ClientMessageStatus.Scheduled, m!.Status);
        Assert.Equal("0820000000", m.To);
        Assert.StartsWith("Happy birthday, Thandi! Everyone at Test Lender", m.Body);
    }

    [Fact]
    public async Task The_same_message_is_never_queued_twice()
    {
        var (db, _, client) = Setup();
        var svc = Service(db);
        Assert.NotNull(await svc.QueueAsync(client.Id, null, "D1", "D1:x"));
        await db.SaveChangesAsync();
        Assert.Null(await svc.QueueAsync(client.Id, null, "D1", "D1:x"));
    }

    [Fact]
    public async Task A_letter_without_a_signatory_is_held_and_staff_are_alerted()
    {
        var (db, _, client) = Setup(letterDetails: false);
        var m = await Service(db).QueueAsync(client.Id, null, "L9", "L9:x");
        await db.SaveChangesAsync();
        Assert.Equal(ClientMessageStatus.Held, m!.Status);
        Assert.Contains("SignatoryName", m.Note);
        Assert.Single(db.Notifications.Where(n => n.Kind == "Message"));
    }

    [Fact]
    public async Task Clients_who_opted_out_get_no_birthday_messages()
    {
        var (db, _, client) = Setup();
        client.MilestoneMessagesOff = true;
        await db.SaveChangesAsync();
        Assert.Null(await Service(db).QueueAsync(client.Id, null, "D1", "D1:y"));
    }

    [Fact]
    public async Task Email_goes_in_the_sending_hours_and_sms_waits_for_a_provider()
    {
        var (db, _, client) = Setup();
        var sender = new Recorder();
        var svc = Service(db, sender);
        await svc.QueueAsync(client.Id, null, "D1", "D1:z");
        await svc.QueueAsync(client.Id, null, "L9", "L9:z");
        await db.SaveChangesAsync();

        // Wednesday 3 March 2027, 10:00 SAST.
        var sent = await svc.DeliverDueAsync(new DateTime(2027, 3, 3, 8, 0, 0, DateTimeKind.Utc));
        Assert.Equal(2, sent);
        Assert.Equal(ClientMessageStatus.WaitingForProvider, db.ClientMessages.Single(m => m.Code == "D1").Status);
        Assert.Equal(ClientMessageStatus.Sent, db.ClientMessages.Single(m => m.Code == "L9").Status);
        Assert.Single(sender.Sent);
        Assert.Contains("Registered credit provider NCRCP0000", sender.Sent[0].Body);
    }

    [Fact]
    public async Task Nothing_goes_after_a_death_except_the_letter_to_the_executor()
    {
        var (db, _, client) = Setup();
        client.DeceasedOn = new DateTime(2027, 1, 5);
        client.ExecutorName = "Sipho Test";
        client.ExecutorEmail = "sipho@family.test";
        await db.SaveChangesAsync();
        var svc = Service(db);
        Assert.Null(await svc.QueueAsync(client.Id, null, "D1", "D1:d"));
        var l11 = await svc.QueueAsync(client.Id, null, "L11", "L11:d", new Dictionary<string, string?> { ["LoanRef"] = "LN1", ["InsurerName"] = "Insurer", ["InsurerClaimContact"] = "0800" });
        Assert.Equal(ClientMessageStatus.ToReview, l11!.Status);
        Assert.Equal("sipho@family.test", l11.To);
    }

    private sealed class Recorder : IMessageSender
    {
        public List<OutgoingMessage> Sent { get; } = new();
        public bool IsStubbed => false;
        public Task<SendResult> SendAsync(OutgoingMessage message, CancellationToken ct = default)
        {
            Sent.Add(message);
            return Task.FromResult(new SendResult(true, MessageStatus.Sent));
        }
    }
}
