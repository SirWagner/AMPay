using AMPay.Domain.Enums;

namespace AMPay.Domain.Entities;

/// <summary>
/// A charge a person or an event added to a loan outside its schedule: the section 129 default
/// letter (court tariff plus delivery), or an actual collection cost with its proof.
/// </summary>
public class LoanCharge
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid LoanId { get; set; }
    public Loan? Loan { get; set; }

    public LoanChargeKind Kind { get; set; }
    public decimal Amount { get; set; }
    /// <summary>The SAST date the charge applies from.</summary>
    public DateTime ChargeDate { get; set; }
    public string? Description { get; set; }
    /// <summary>Invoice number or other proof of an actual collection cost.</summary>
    public string? ProofReference { get; set; }

    public string? CreatedByUserId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// One of the LoanFlow client message texts (A1-D6 SMS, L1-L11 letters). Words in {curly
/// brackets} are filled from the lender, client and loan. Each lender has its own copy to edit.
/// </summary>
public class MessageTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }

    /// <summary>A1, B2, C4, L4 ...</summary>
    public string Code { get; set; } = string.Empty;
    public MessageChannel Channel { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>When it goes out, in words.</summary>
    public string When { get; set; } = string.Empty;
    /// <summary>The heading of a letter or the subject of an email.</summary>
    public string? Heading { get; set; }
    public string Body { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
    public DateTime? UpdatedUtc { get; set; }
}

/// <summary>
/// One message to one client: scheduled, held, sent, or (for the default notice) printed and
/// delivered by registered mail or by hand. The record of every message the rules require.
/// </summary>
public class ClientMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid ClientId { get; set; }
    public Client? Client { get; set; }
    public Guid? LoanId { get; set; }
    public Loan? Loan { get; set; }

    public string Code { get; set; } = string.Empty;
    public MessageChannel Channel { get; set; }
    /// <summary>The number, email address or postal address it goes to.</summary>
    public string? To { get; set; }
    public string? Heading { get; set; }
    public string Body { get; set; } = string.Empty;

    public ClientMessageStatus Status { get; set; }
    /// <summary>Why it is held or was cancelled: a missing field, a payment just received, a hold on the loan.</summary>
    public string? Note { get; set; }

    /// <summary>Stops the same message going twice: code, loan and the event it is about.</summary>
    public string DedupeKey { get; set; } = string.Empty;

    public DateTime ScheduledForUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SentUtc { get; set; }
    public string? DeliveryResult { get; set; }

    // ---- Letters by registered mail or by hand (L4, L5) ----
    public DateTime? PostedOn { get; set; }
    public string? TrackingNumber { get; set; }
    public DateTime? DeliveredOn { get; set; }
    /// <summary>Who signed for it, for delivery by hand.</summary>
    public string? DeliveredTo { get; set; }

    public string? HandledByUserId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
