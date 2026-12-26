namespace AMPay.Domain.Entities;

public enum SettlementQuoteStatus
{
    /// <summary>Delivered and binding until <see cref="SettlementQuote.ExpiresOn"/>.</summary>
    Issued = 1,
    /// <summary>The amount cleared in time; the loan is settled.</summary>
    Paid = 2,
    /// <summary>Replaced by a newer statement or withdrawn by staff.</summary>
    Cancelled = 4
}

public enum SettlementRequestedVia
{
    Staff = 1,
    Portal = 2
}

/// <summary>
/// A settlement statement (NCA s113/s125): the exact amount that closes a loan, worked out once
/// from the ledger and locked. Every component is stored so the figure the lender is bound to
/// honour never changes when the loan is recalculated later.
/// </summary>
public class SettlementQuote
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Guid LoanId { get; set; }
    public Loan? Loan { get; set; }
    public Guid ClientId { get; set; }

    /// <summary>LN-000013/S1, S2 ...</summary>
    public string Reference { get; set; } = string.Empty;
    public int Issue { get; set; }
    public SettlementQuoteStatus Status { get; set; } = SettlementQuoteStatus.Issued;

    // Dates
    public SettlementRequestedVia RequestedVia { get; set; }
    public string? RequestedByUserId { get; set; }
    public DateTime RequestedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>The date the amount is worked out for (SAST calendar date).</summary>
    public DateTime SettlementDate { get; set; }
    public DateTime IssuedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? DeliveredUtc { get; set; }
    /// <summary>Last day the amount may be paid: five business days after delivery (s113).</summary>
    public DateTime ExpiresOn { get; set; }

    // Amounts, as on the statement
    public decimal AmountLent { get; set; }
    public decimal FeesLevied { get; set; }
    public decimal InterestAccrued { get; set; }
    public decimal InsuranceLevied { get; set; }
    public decimal CollectionCosts { get; set; }
    public decimal DefaultAdministrationCosts { get; set; }
    public decimal LegalFees { get; set; }
    public decimal PaymentsReceived { get; set; }
    public decimal OutstandingBalance { get; set; }
    /// <summary>Interest earned up to the settlement date but not yet posted.</summary>
    public decimal ChargeableInterest { get; set; }
    /// <summary>Service fee, VAT and insurance for the current period, not yet posted.</summary>
    public decimal ChargeableFees { get; set; }
    public decimal SettlementAmount { get; set; }

    public decimal AnnualInterestRate { get; set; }
    public int InstalmentsTotal { get; set; }
    public int InstalmentsRemaining { get; set; }
    public decimal ArrearsAmount { get; set; }

    // Delivery
    public string? DeliveryChannel { get; set; }
    public string? Recipient { get; set; }
    public string? AccessTokenHash { get; set; }
    public Guid? PayNowTransactionId { get; set; }

    // Accepted online
    public DateTime? AcceptedUtc { get; set; }
    public string? AcceptedName { get; set; }
    public string? AcceptedIp { get; set; }
    public string? AcceptedUserAgent { get; set; }
    public int FailedAttempts { get; set; }

    // Outcome
    public DateTime? PaidUtc { get; set; }
    public decimal? PaidAmount { get; set; }
    /// <summary>Money received beyond the settlement amount, to be refunded.</summary>
    public decimal? RefundDue { get; set; }
    public DateTime? CancelledUtc { get; set; }
    public string? CancelledReason { get; set; }

    /// <summary>Binding and payable: issued and not past its expiry date.</summary>
    public bool IsOpenOn(DateTime sastToday) => Status == SettlementQuoteStatus.Issued && sastToday.Date <= ExpiresOn.Date;
    public bool IsExpiredOn(DateTime sastToday) => Status == SettlementQuoteStatus.Issued && sastToday.Date > ExpiresOn.Date;
}
