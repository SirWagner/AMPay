using System.Globalization;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Credit;
using AMPay.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Services;

/// <summary>
/// Queues and delivers the LoanFlow client messages. A message is composed when it is queued
/// (held, with staff alerted, if any field is empty), checked again just before it goes, and
/// recorded whatever happens. SMS waits for an SMS provider; email goes now; the default notice
/// and the bureau notice wait to be printed and sent by registered mail or by hand.
/// </summary>
public class ClientMessageService
{
    private readonly AppDbContext _db;
    private readonly IMessageSender _sender;
    private readonly ILogger<ClientMessageService> _log;

    public ClientMessageService(AppDbContext db, IMessageSender sender, ILogger<ClientMessageService> log)
    {
        _db = db;
        _sender = sender;
        _log = log;
    }

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public static string Money(decimal v) => LoanAccounts.Money(v);
    public static string Day(DateTime d) => d.ToString("d MMMM yyyy", Inv);

    // ------------------------------------------------------------------ queueing

    /// <summary>
    /// Queues one message unless one with the same key exists. Returns the message, or null when
    /// it was already queued, the template is switched off, or nothing can be sent to the client.
    /// </summary>
    public async Task<ClientMessage?> QueueAsync(Guid clientId, Guid? loanId, string code, string dedupeKey,
        IDictionary<string, string?>? extra = null, DateTime? sendFromUtc = null, CancellationToken ct = default)
    {
        var client = await _db.Clients.Include(c => c.Addresses).FirstOrDefaultAsync(c => c.Id == clientId, ct);
        if (client is null) return null;
        if (await _db.ClientMessages.AnyAsync(m => m.TenantId == client.TenantId && m.DedupeKey == dedupeKey, ct)) return null;

        var template = await _db.MessageTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TenantId == client.TenantId && t.Code == code, ct);
        if (template is null || !template.Enabled) return null;

        var tenant = await _db.Tenants.AsNoTracking().FirstAsync(t => t.Id == client.TenantId, ct);
        var loan = loanId is null ? null : await _db.Loans.Include(l => l.Schedule).Include(l => l.Collections)
            .FirstOrDefaultAsync(l => l.Id == loanId, ct);

        // Milestone messages are opt-out; after a death only the letter to the executor goes.
        if (MessageTemplateDefaults.Milestone.Contains(code) && client.MilestoneMessagesOff) return null;
        if (client.DeceasedOn is not null && code != "L11") return null;

        var fields = await FieldsAsync(tenant, client, loan, ct);
        if (extra is not null) foreach (var kv in extra) fields[kv.Key] = kv.Value;

        var channel = template.Channel;
        var to = To(client, channel, code);
        var (heading, body, missing) = Compose(template, fields, tenant);
        if (string.IsNullOrWhiteSpace(to)) missing = missing.Append(channel == MessageChannel.Sms ? "client mobile number" : channel == MessageChannel.Email ? "client email address" : "client postal address").ToList();

        var msg = new ClientMessage
        {
            TenantId = client.TenantId, ClientId = client.Id, LoanId = loan?.Id, Code = code, Channel = channel,
            To = to, Heading = heading, Body = body, DedupeKey = dedupeKey,
            ScheduledForUtc = sendFromUtc ?? DateTime.UtcNow
        };

        if (missing.Count > 0)
        {
            msg.Status = ClientMessageStatus.Held;
            msg.Note = "Not sent: empty field(s) " + string.Join(", ", missing) + ". Fill them in, then release it.";
            Alert(msg, client, $"{code} held for {client.FullName}: {string.Join(", ", missing)} empty");
        }
        else if (code == "L11")
        {
            msg.Status = ClientMessageStatus.ToReview;
            msg.Note = "Check this letter before it goes.";
            Alert(msg, client, $"Letter to the executor of {client.FullName} is waiting to be checked");
        }
        else if (channel == MessageChannel.Letter)
        {
            msg.Status = ClientMessageStatus.ToPost;
            msg.Note = "Print and send by registered mail or deliver by hand. Never by SMS, WhatsApp or email.";
            Alert(msg, client, $"{code} to print and post for {client.FullName}");
        }
        else msg.Status = ClientMessageStatus.Scheduled;

        _db.ClientMessages.Add(msg);
        return msg;
    }

    private void Alert(ClientMessage msg, Client client, string title) =>
        _db.Notifications.Add(new Notification
        {
            TenantId = msg.TenantId, Kind = "Message", Tone = NotificationTone.Attention, ClientId = client.Id,
            Title = title, Link = "/ClientMessages"
        });

    public static string? To(Client client, MessageChannel channel, string code)
    {
        var addresses = client.Addresses.OrderBy(a => a.AddressType == AddressType.Postal ? 0 : a.AddressType == AddressType.Physical ? 1 : 2).ToList();
        if (code == "L11") return client.ExecutorEmail ?? client.ExecutorAddress;
        return channel switch
        {
            MessageChannel.Sms => addresses.Select(a => a.MobileNumber).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)),
            MessageChannel.Email => addresses.Select(a => a.EmailAddress).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)),
            _ => addresses.Where(a => !string.IsNullOrWhiteSpace(a.Line1))
                .Select(a => string.Join(", ", new[] { a.Line1, a.Line2, a.Suburb, a.City, a.PostalCode }.Where(s => !string.IsNullOrWhiteSpace(s))))
                .FirstOrDefault()
        };
    }

    /// <summary>Fills the template. Letters get the common close and footer, which need the lender's real details.</summary>
    public static (string? Heading, string Body, List<string> Missing) Compose(MessageTemplate t, IReadOnlyDictionary<string, string?> fields, Tenant tenant)
    {
        var text = t.Body;
        if (t.Channel != MessageChannel.Sms)
            text += "\n\n" + MessageTemplateDefaults.SignOff(t.Code) + "\n{SignatoryName}\n{SignatoryTitle}\n{LenderLegalName}" +
                    "\n\n{LenderLegalName} · Registered credit provider {LenderNCRNumber} · {LenderPhone} · {LenderEmail}";
        var (body, missing) = MessageFields.Fill(text, fields);
        string? heading = null;
        if (t.Heading is not null)
        {
            var (h, m2) = MessageFields.Fill(t.Heading, fields);
            heading = h;
            missing = missing.Concat(m2).Distinct().ToList();
        }
        return (heading, body, missing.ToList());
    }

    /// <summary>Every field the texts use that can be read from the lender, the client and the loan.</summary>
    public async Task<Dictionary<string, string?>> FieldsAsync(Tenant tenant, Client client, Loan? loan, CancellationToken ct)
    {
        var today = Sast.DateOf(DateTime.UtcNow);
        var f = new Dictionary<string, string?>
        {
            ["LenderName"] = string.IsNullOrWhiteSpace(tenant.TradingName) ? tenant.Name : tenant.TradingName,
            ["LenderLegalName"] = tenant.Name,
            ["LenderPhone"] = tenant.ContactNumber,
            ["LenderEmail"] = tenant.ContactEmail,
            ["LenderNCRNumber"] = tenant.NcrNumber,
            ["LenderBankDetails"] = tenant.BankDetailsForLetters,
            ["SignatoryName"] = tenant.SignatoryName,
            ["SignatoryTitle"] = tenant.SignatoryTitle,
            ["BureauName"] = tenant.BureauName,
            ["InsurerName"] = tenant.CreditLifeUnderwriter,
            ["InsurerClaimContact"] = tenant.CreditLifeAdministrator,
            ["OTPMinutes"] = tenant.OtpMinutes.ToString(Inv),
            ["FirstName"] = client.FirstName,
            ["ClientFullName"] = client.FullName,
            ["ExecutorName"] = client.ExecutorName,
            ["BalanceDate"] = Day(today)
        };

        var firstPayout = await _db.Loans.AsNoTracking()
            .Where(l => l.ClientId == client.Id && l.DisbursedUtc != null).MinAsync(l => (DateTime?)l.DisbursedUtc, ct);
        if (firstPayout is { } fp)
        {
            var years = today.Year - Sast.DateOf(fp).Year - (today.DayOfYear < Sast.DateOf(fp).DayOfYear ? 1 : 0);
            f["ClientYears"] = years == 1 ? "1 year" : $"{years} years";
        }

        if (loan is null) return f;
        f["LoanRef"] = loan.LoanNumber;
        f["LoanAmount"] = Money(loan.Principal);
        f["TotalRepayable"] = Money(loan.TotalRepayable);
        f["InterestRate"] = loan.InterestMethod == InterestMethod.AnnualBy365
            ? $"{loan.MonthlyInterestRate * 100m:0.##}% per month ({loan.MonthlyInterestRate * 1200m:0.##}% a year)"
            : $"{loan.MonthlyInterestRate * 100m:0.##}% per month";
        if (loan.DisbursedUtc is { } paid) f["PayoutDate"] = Day(Sast.DateOf(paid));

        if (loan.DisbursedUtc is not null)
        {
            var v = await LoanAccounts.ForAsync(_db, loan, today, ct);
            f["OutstandingBalance"] = Money(v.Outstanding);
            f["OverdueBreakdown"] = LoanAccounts.Breakdown(v);
            var due = v.OldestMissed ?? v.NextDue;
            if (due is not null)
            {
                f["DueDate"] = Day(due.DueDate);
                f["AmountDue"] = Money(Math.Max(0m, due.InstalmentTotal - due.PaidAmount));
            }
        }
        else if (loan.Schedule.OrderBy(s => s.InstalmentNumber).FirstOrDefault() is { } first)
        {
            f["DueDate"] = Day(first.DueDate);
            f["AmountDue"] = Money(first.InstalmentTotal);
        }

        if (loan.Status == LoanStatus.Settled)
        {
            var last = loan.Collections.Where(c => c.Status == CollectionStatus.Successful)
                .Max(c => (DateTime?)(c.ReceivedUtc ?? c.CreatedUtc));
            if (last is { } l) f["PaidUpDate"] = Day(Sast.DateOf(l));
        }
        return f;
    }

    // ------------------------------------------------------------------ delivery

    /// <summary>Sends what is due now and allowed now. Returns how many went (or were handed to the SMS queue).</summary>
    public async Task<int> DeliverDueAsync(DateTime utcNow, CancellationToken ct = default)
    {
        var sastNow = Sast.ToLocal(utcNow);
        var today = sastNow.Date;
        var due = await _db.ClientMessages
            .Where(m => m.Status == ClientMessageStatus.Scheduled && m.ScheduledForUtc <= utcNow)
            .OrderBy(m => m.ScheduledForUtc).Take(200).ToListAsync(ct);
        var done = 0;

        foreach (var m in due)
        {
            if (!MessageRules.MaySendAt(m.Code, sastNow))
            {
                m.ScheduledForUtc = MessageRules.NextSendTime(m.Code, sastNow).Add(-Sast.Offset);
                continue;
            }

            var stop = await StopReasonAsync(m, today, ct);
            if (stop is not null)
            {
                if (stop.StartsWith("WAIT:"))
                {
                    m.Note = stop[5..];
                    m.ScheduledForUtc = MessageRules.NextSendTime(m.Code, today.AddDays(1).AddHours(8)).Add(-Sast.Offset);
                }
                else
                {
                    m.Status = ClientMessageStatus.Cancelled;
                    m.Note = stop;
                }
                continue;
            }

            if (m.Channel == MessageChannel.Sms)
            {
                // No SMS provider is connected yet: the message is ready and waits in the queue.
                m.Status = ClientMessageStatus.WaitingForProvider;
                m.SentUtc = utcNow;
                m.Note = "Ready. Waiting for an SMS provider to be connected.";
                done++;
                continue;
            }

            var result = await _sender.SendAsync(new OutgoingMessage(MessageChannel.Email, m.To!, m.Body, m.Heading,
                m.TenantId, $"ClientMessage:{m.Code}"), ct);
            m.Status = result.Delivered || result.Status == MessageStatus.Stubbed ? ClientMessageStatus.Sent : ClientMessageStatus.Failed;
            m.SentUtc = utcNow;
            m.DeliveryResult = result.Delivered ? "Sent" : result.Status == MessageStatus.Stubbed ? "Recorded only (email not configured)" : result.Error;
            done++;
        }

        await _db.SaveChangesAsync(ct);
        return done;
    }

    /// <summary>
    /// The last check before a message goes: cancelled if the loan is paid or under a hold, the
    /// client has died or opted out; put off a day if a late SMS already went today or a
    /// birthday-type message meets an overdue loan. Null when it may go.
    /// </summary>
    private async Task<string?> StopReasonAsync(ClientMessage m, DateTime today, CancellationToken ct)
    {
        var client = await _db.Clients.AsNoTracking().FirstAsync(c => c.Id == m.ClientId, ct);
        if (client.DeceasedOn is not null && m.Code != "L11") return "Cancelled: the client has died.";
        if (MessageTemplateDefaults.Milestone.Contains(m.Code))
        {
            if (client.MilestoneMessagesOff) return "Cancelled: the client turned off birthday and milestone messages.";
            if (m.ScheduledForUtc < DateTime.UtcNow.AddDays(-3)) return "Cancelled: held too long while a loan was overdue.";
            var loans = await _db.Loans.Include(l => l.Schedule).Include(l => l.Collections)
                .Where(l => l.ClientId == m.ClientId && l.Status == LoanStatus.Disbursed).ToListAsync(ct);
            foreach (var l in loans)
                if ((await LoanAccounts.ForAsync(_db, l, today, ct)).Overdue > 0.005m)
                    return "WAIT:Held while a loan is overdue.";
        }

        if (m.LoanId is null) return null;
        var loan = await _db.Loans.Include(l => l.Schedule).Include(l => l.Collections).FirstAsync(l => l.Id == m.LoanId, ct);
        if (MessageRules.StoppedByHold(m.Code, loan.CollectionHold)) return $"Cancelled: collection is paused ({loan.CollectionHold}).";

        if (MessageTemplateDefaults.LatePayment.Contains(m.Code))
        {
            if (loan.Status != LoanStatus.Disbursed) return "Cancelled: the loan is no longer being collected.";
            var v = await LoanAccounts.ForAsync(_db, loan, today, ct);
            if (v.Overdue <= 0.005m) return "Cancelled: paid before it went.";
            if (m.Channel == MessageChannel.Sms)
            {
                var startUtc = Sast.StartUtc(today);
                var lateCodes = MessageTemplateDefaults.LatePayment.ToList();
                var already = await _db.ClientMessages.AnyAsync(o => o.ClientId == m.ClientId && o.Id != m.Id &&
                    o.Channel == MessageChannel.Sms && lateCodes.Contains(o.Code) && o.SentUtc >= startUtc &&
                    (o.Status == ClientMessageStatus.Sent || o.Status == ClientMessageStatus.WaitingForProvider), ct);
                if (already) return "WAIT:One late-payment SMS a day.";
            }
        }
        if (m.Code == "B1" && loan.Status != LoanStatus.Disbursed) return "Cancelled: the loan is no longer being collected.";
        return null;
    }
}
