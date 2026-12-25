using System.Net;
using System.Net.Mail;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Messaging;
using AMPay.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AMPay.Infrastructure.Messaging;

/// <summary>The mailbox AM-Pay sends client email from (SMTP, port 587 with STARTTLS).</summary>
public class EmailOptions
{
    public const string SectionName = "Email";

    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>The From address; defaults to the username.</summary>
    public string? From { get; set; }
    public string? FromName { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);
}

/// <summary>
/// Delivers email through the configured mailbox; SMS is still only recorded (no SMS provider yet).
/// Every message is written to the outbox as the audit trail, with the audit body (link withheld)
/// in place of the real body when one is given.
/// </summary>
public class SmtpMessageSender : IMessageSender
{
    private readonly AppDbContext _db;
    private readonly EmailOptions _options;
    private readonly ILogger<SmtpMessageSender> _log;

    public SmtpMessageSender(AppDbContext db, IOptions<EmailOptions> options, ILogger<SmtpMessageSender> log)
    {
        _db = db;
        _options = options.Value;
        _log = log;
    }

    /// <summary>Email is delivered, so the screens no longer say "nothing reached the client".</summary>
    public bool IsStubbed => false;

    public async Task<SendResult> SendAsync(OutgoingMessage message, CancellationToken ct = default)
    {
        var row = new OutboundMessage
        {
            TenantId = message.TenantId,
            Channel = message.Channel,
            To = message.To,
            Subject = message.Subject,
            Body = message.AuditBody ?? message.Body,
            Context = message.Context,
            Status = MessageStatus.Stubbed
        };
        _db.OutboundMessages.Add(row);

        SendResult result;
        if (message.Channel != MessageChannel.Email)
        {
            _log.LogWarning("SMS to {To} ({Context}) recorded only - no SMS provider is connected.", Mask(message.To), message.Context);
            result = new SendResult(false, MessageStatus.Stubbed);
        }
        else
        {
            try
            {
                using var client = new SmtpClient(_options.Host!, _options.Port)
                {
                    EnableSsl = true,
                    Credentials = new NetworkCredential(_options.Username, _options.Password),
                    Timeout = 30000
                };
                var from = string.IsNullOrWhiteSpace(_options.From) ? _options.Username! : _options.From!;
                using var mail = new MailMessage
                {
                    From = new MailAddress(from, _options.FromName ?? ""),
                    Subject = message.Subject ?? "",
                    Body = message.Body,
                    IsBodyHtml = false
                };
                mail.To.Add(message.To);
                foreach (var file in message.Attachments ?? Array.Empty<MessageAttachment>())
                    mail.Attachments.Add(new Attachment(new MemoryStream(file.Content), file.FileName, file.ContentType));
                await client.SendMailAsync(mail, ct);

                row.Status = MessageStatus.Sent;
                _log.LogInformation("Email to {To} ({Context}) sent.", Mask(message.To), message.Context);
                result = new SendResult(true, MessageStatus.Sent);
            }
            catch (Exception ex) when (ex is SmtpException or FormatException or InvalidOperationException)
            {
                row.Status = MessageStatus.Failed;
                _log.LogError("Email to {To} ({Context}) failed: {Error}", Mask(message.To), message.Context, ex.Message);
                result = new SendResult(false, MessageStatus.Failed, ex.Message);
            }
        }

        await _db.SaveChangesAsync(ct);
        return result;
    }

    private static string Mask(string to) =>
        to.Length <= 4 ? "****" : new string('*', to.Length - 4) + to[^4..];
}
