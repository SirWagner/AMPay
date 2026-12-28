using AMPay.Domain.Enums;

namespace AMPay.Domain.Entities;

/// <summary>
/// A customer trading under the AM-Pay ISV: an NCR-registered lender or a merchant.
/// AM-Pay itself exists as the single tenant with <see cref="IsPlatformOwner"/> set,
/// which is what gives the platform (sudo) user something to belong to.
/// Every tenant holds its own Netcash merchant account and its own set of service keys.
/// </summary>
public class Tenant
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;
    public string? TradingName { get; set; }
    public string? RegistrationNumber { get; set; }

    /// <summary>NCR credit provider number, e.g. NCRCP9166. Null for non-lending merchants.</summary>
    public string? NcrNumber { get; set; }

    /// <summary>Netcash merchant account number: 11 digits, starts with 5 (N11).</summary>
    public string? NetcashAccountNumber { get; set; }

    /// <summary>True for AM-Pay Fintech itself. Exactly one tenant may set this.</summary>
    public bool IsPlatformOwner { get; set; }

    public TenantStatus Status { get; set; } = TenantStatus.Onboarding;

    public string? ContactEmail { get; set; }
    public string? ContactNumber { get; set; }

    // ---- Shown on the contract as the credit provider's details ----

    public string? VatNumber { get; set; }
    public string? PhysicalAddress { get; set; }
    public string? PostalAddress { get; set; }

    /// <summary>The credit life underwriter, e.g. "Clientèle Life Assurance Company Limited (FSP 15268)".</summary>
    public string? CreditLifeUnderwriter { get; set; }

    /// <summary>The administrator, e.g. "Kepler Risk Services (Pty) Ltd".</summary>
    public string? CreditLifeAdministrator { get; set; }

    // Self-service portal.

    /// <summary>
    /// The code in the lender's public application link, e.g. GRN4KX in /a/GRN4KX. Null
    /// until the lender is given a link. Regenerating it kills the old link.
    /// </summary>
    public string? SelfServiceCode { get; set; }

    /// <summary>Cell number behind the portal's "Chat on WhatsApp" button. None shows no button.</summary>
    public string? AdvisorWhatsApp { get; set; }

    /// <summary>When the portal last accepted this lender's details and packages.</summary>
    public DateTime? PortalSyncedUtc { get; set; }

    // Lending settings.

    /// <summary>
    /// The money the lender has set aside for lending. "Capital available" on the dashboard is
    /// this less the principal still out on loan. Null until the lender says.
    /// </summary>
    public decimal? LendingCapital { get; set; }

    /// <summary>Business days after payout during which the client may still cancel. Five is the usual.</summary>
    public int CoolingOffBusinessDays { get; set; } = 5;

    /// <summary>
    /// Days after which a client's good-to-go result is stale and is run again by itself. Facts move
    /// without anyone touching the file: a contract ends, an instalment goes unpaid, a birthday passes.
    /// </summary>
    public int ScreeningRecheckDays { get; set; } = 30;

    // ---- Charges (the lender's settings in the 27 December 2026 charge notes) ----

    /// <summary>VAT-registered: VAT is added to the initiation and service fees. The VAT number is <see cref="VatNumber"/>.</summary>
    public bool VatRegistered { get; set; }
    public int YearStartMonth { get; set; } = 1;
    public int YearStartDay { get; set; } = 1;
    public bool PriorLoansThisLenderOnly { get; set; } = true;
    public bool InterestOnInitiationFee { get; set; }
    public bool KeepInitiationFeeOnSettlement { get; set; } = true;
    public bool CpiFullMonthForPart { get; set; } = true;
    public bool ServiceFeeAfterFinalDue { get; set; } = true;
    public bool CpiAfterFinalDue { get; set; }
    public bool DevelopmentalCreditProvider { get; set; }
    public bool EarlyTerminationCharge { get; set; }
    public string CpiProvider { get; set; } = "Universal";

    // ---- Letters and messages ----

    /// <summary>The person allowed to sign letters, and their title.</summary>
    public string? SignatoryName { get; set; }
    public string? SignatoryTitle { get; set; }
    /// <summary>The verified bank details clients pay into, as printed on letters.</summary>
    public string? BankDetailsForLetters { get; set; }
    /// <summary>The credit bureau the lender reports to.</summary>
    public string? BureauName { get; set; } = "Experian";
    public int ReminderDaysBefore { get; set; } = 3;
    public int MissedDaysAfter { get; set; } = 1;
    public int HelpDaysAfter { get; set; } = 5;
    public int LateLetterDaysAfter { get; set; } = 7;
    public int DefaultNoticeBusinessDaysAfter { get; set; } = 10;
    public int OtpMinutes { get; set; } = 10;

    /// <summary>Automatic client messages (reminders, late notices, birthdays). Off until a person turns them on.</summary>
    public bool AutoMessagesOn { get; set; }
    /// <summary>Only events on or after this SAST day start automatic messages, so turning them on never messages the whole book about the past.</summary>
    public DateTime? AutoMessagesFrom { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedUtc { get; set; }

    public ICollection<TenantServiceKey> ServiceKeys { get; set; } = new List<TenantServiceKey>();
    public ICollection<Client> Clients { get; set; } = new List<Client>();
}

/// <summary>
/// A Netcash service key held by a tenant.
/// <para>
/// The key itself is deliberately NOT stored here. <see cref="SecretName"/> is a pointer into
/// the secret store (user-secrets in development, Azure Key Vault in production) so that a
/// database dump never exposes live payment credentials. See INetcashSecretStore.
/// </para>
/// </summary>
public class TenantServiceKey
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TenantId { get; set; }
    public Tenant? Tenant { get; set; }

    public NetcashServiceId ServiceId { get; set; }

    /// <summary>Secret-store lookup name, e.g. "netcash:5123456789:1". Never the key value.</summary>
    public string SecretName { get; set; } = string.Empty;

    /// <summary>Last 4 characters of the GUID, for operator recognition in the UI. Not sensitive.</summary>
    public string? KeyHint { get; set; }

    public ServiceKeyStatus Status { get; set; } = ServiceKeyStatus.Unverified;
    public DateTime? LastValidatedUtc { get; set; }
    public string? LastValidationMessage { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Netcash requires revalidation at least every 24 hours and on each login.
    /// Three failures inside 10 minutes locks the merchant account, so callers must respect this.
    /// </summary>
    public bool NeedsRevalidation =>
        LastValidatedUtc is null || DateTime.UtcNow - LastValidatedUtc > TimeSpan.FromHours(24);
}
