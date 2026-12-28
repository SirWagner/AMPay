namespace AMPay.Domain.Enums;

/// <summary>Netcash service identifiers. Each maps to a separate service key on the merchant account.</summary>
public enum NetcashServiceId
{
    DebitOrders = 1,
    CreditorPayments = 2,
    RiskReports = 3,
    Account = 5,
    SalaryPayments = 10,
    PayNow = 14
}

/// <summary>Result of ValidateServiceKey against the NIWS_Partner endpoint.</summary>
public enum ServiceKeyStatus
{
    Unverified = 0,
    Validated = 1,
    NoActiveService = 105,
    NoActiveServiceKey = 106,
    AuthenticationFailed = 100,
    AccountLockedOut = 201,
    ServiceError = 200
}

public enum TenantStatus { Onboarding = 0, Active = 1, Suspended = 2, Closed = 3 }

/// <summary>
/// Where a client sits in the onboarding lifecycle.
/// <para>
/// Captured, Onboarded and Active are deliberately distinct. A captured client is data in
/// the system; an onboarded client has had that data verified against documents by someone
/// other than the person who captured it; an active client is one with money on the street.
/// Collapsing the three loses the ability to answer "how many real, lendable clients do we
/// have" - which is the number that actually matters.
/// </para>
/// <para>
/// The first four values keep their original numbers. Renumbering would silently restate
/// every client row already on file.
/// </para>
/// </summary>
public enum ClientStatus
{
    /// <summary>Capture started, wizard incomplete. Not a client yet.</summary>
    Draft = 0,

    /// <summary>Verified and currently holding at least one disbursed loan.</summary>
    Active = 1,

    /// <summary>Trading halted. No new credit, existing collections continue.</summary>
    Suspended = 2,

    /// <summary>File closed. No further activity.</summary>
    Closed = 3,

    /// <summary>Capture complete and consented, but nothing has been verified yet.</summary>
    Captured = 4,

    /// <summary>Documents submitted and sitting with a reviewer.</summary>
    PendingVerification = 5,

    /// <summary>Documents approved. Eligible to borrow, but not yet borrowing.</summary>
    Onboarded = 6,

    /// <summary>Verification failed. Retained for audit, cannot be lent to.</summary>
    Declined = 7
}

/// <summary>
/// Presentation for <see cref="ClientStatus"/>: the label an operator reads, the order the
/// lifecycle runs in, and the pipeline stage a status rolls up to.
/// </summary>
public static class ClientStatusInfo
{
    /// <summary>The lifecycle in the order it actually happens, for pipeline reporting.</summary>
    public static readonly IReadOnlyList<ClientStatus> Pipeline = new[]
    {
        ClientStatus.Draft,
        ClientStatus.Captured,
        ClientStatus.PendingVerification,
        ClientStatus.Onboarded,
        ClientStatus.Active
    };

    public static string Label(ClientStatus status) => status switch
    {
        ClientStatus.Draft => "Capture in progress",
        ClientStatus.Captured => "Captured",
        ClientStatus.PendingVerification => "Awaiting verification",
        ClientStatus.Onboarded => "Onboarded",
        ClientStatus.Active => "Active",
        ClientStatus.Suspended => "Suspended",
        ClientStatus.Closed => "Closed",
        ClientStatus.Declined => "Declined",
        _ => status.ToString()
    };

    /// <summary>One line explaining what the status means and what happens next.</summary>
    public static string Description(ClientStatus status) => status switch
    {
        ClientStatus.Draft => "Onboarding has been started but not completed.",
        ClientStatus.Captured => "All details captured. Supporting documents are still required.",
        ClientStatus.PendingVerification => "Documents uploaded and awaiting review.",
        ClientStatus.Onboarded => "Verified and eligible for credit. No loan raised yet.",
        ClientStatus.Active => "Holds at least one disbursed loan.",
        ClientStatus.Suspended => "Trading suspended. No new credit may be advanced.",
        ClientStatus.Closed => "File closed.",
        ClientStatus.Declined => "Verification was unsuccessful.",
        _ => string.Empty
    };

    /// <summary>True when the client may have a loan raised against them.</summary>
    public static bool CanBorrow(ClientStatus status) =>
        status is ClientStatus.Onboarded or ClientStatus.Active;
}

/// <summary>Netcash field 133 / BankAccountType. Netcash accepts 1 and 2 only.</summary>
public enum BankAccountType { Cheque = 1, Savings = 2 }

/// <summary>Netcash field 131 / BankDetailType.</summary>
public enum BankingDetailType { BankAccount = 1, CreditCard = 2 }

/// <summary>Mirrors the Netcash AddMandate DebitFrequency enum exactly.</summary>
public enum DebitFrequency
{
    Monthly = 0,
    Bimonthly = 1,
    ThreeMonthly = 2,
    SixMonthly = 3,
    Annually = 4,
    Weekly = 5,
    Biweekly = 6
}

/// <summary>
/// How a mandate is authenticated. TT1 answers in-session; TT2 answers later via NetConnector postback.
/// </summary>
public enum MandateType
{
    /// <summary>Real-time DebiCheck via DebiCheckAuthenticate. Requires a real-time mandate template.</summary>
    DebiCheckTt1RealTime = 1,
    /// <summary>Batch DebiCheck via BatchFileUpload. Requires the masterfile entry to exist first.</summary>
    DebiCheckTt2Batch = 2,
    /// <summary>Delayed TT1 - submitted in batch, authenticated by the debtor out of band.</summary>
    DebiCheckDelayedTt1 = 3,
    /// <summary>Netcash electronic mandate (AddMandate) - debtor signs on a hosted Netcash page.</summary>
    NetcashEMandate = 4
}

/// <summary>
/// Mandate lifecycle. TT1 can reach Authenticated synchronously; TT2 passes through
/// SubmittedToBank and waits for the DEBICHECKRESULT postback.
/// </summary>
public enum MandateStatus
{
    Draft = 0,
    PendingMasterfile = 1,
    SubmittedToBank = 2,
    AwaitingDebtorAuthentication = 3,
    Authenticated = 4,
    Rejected = 5,
    Cancelled = 6,
    Amended = 7,
    Failed = 8,
    Expired = 9
}

public enum PaymentStatus { Created = 0, Redirected = 1, Complete = 2, Declined = 3, Cancelled = 4, Expired = 5 }

public enum AddressType { Physical = 0, Postal = 1, Work = 2 }

public enum DocumentType
{
    IdDocument = 0,
    Payslip = 1,
    ProofOfBankAccount = 2,
    ProofOfAddress = 3,
    Combined = 4,
    SignedMandate = 5,
    /// <summary>A credit agreement signed on paper and scanned back in.</summary>
    SignedAgreement = 6,
    /// <summary>The client's photograph, from the webcam or an upload.</summary>
    Photograph = 7,
    /// <summary>A credit bureau report (Compuscan, Experian) attached to an enquiry.</summary>
    CreditReport = 8,
    /// <summary>Three months of the client's bank statements, for the AI money-behaviour assessment.</summary>
    BankStatement = 9,
    Other = 99
}

// ---------------------------------------------------------------------------------------
// Contracts
// ---------------------------------------------------------------------------------------

/// <summary>Where a loan's contract pack is in its life.</summary>
public enum ContractStatus
{
    /// <summary>Generated and frozen, not yet sent. Can still be voided and re-issued.</summary>
    Issued = 0,
    /// <summary>Link sent to the client.</summary>
    Sent = 1,
    /// <summary>The client has proved their cell number and opened the pack.</summary>
    Viewed = 2,
    /// <summary>Signed online or by an uploaded paper copy. Final.</summary>
    Signed = 3,
    /// <summary>Withdrawn before signature - terms changed, sent in error.</summary>
    Voided = 4
}

/// <summary>Where a loan's quote is in its life. The agreement can be issued only from an accepted quote.</summary>
public enum QuoteStatus
{
    /// <summary>Frozen, not yet sent.</summary>
    Issued = 0,
    /// <summary>Link sent to the client.</summary>
    Sent = 1,
    /// <summary>The client has opened the link.</summary>
    Viewed = 2,
    /// <summary>Accepted online with a PIN, or in the branch. Final.</summary>
    Accepted = 3,
    /// <summary>The client said no. Final.</summary>
    Declined = 4,
    /// <summary>Five business days passed without an answer.</summary>
    Expired = 5,
    /// <summary>Withdrawn by the lender - terms changed, loan cancelled.</summary>
    Voided = 6
}

/// <summary>How a quote was accepted.</summary>
public enum QuoteAcceptanceMethod
{
    None = 0,
    /// <summary>On the quote page, with a PIN sent to the client's cell.</summary>
    OnlineOtp = 1,
    /// <summary>In the branch, recorded by staff.</summary>
    InBranch = 2,
    /// <summary>On the page the emailed (or SMSed) link opens; the private link is the authentication.</summary>
    EmailLink = 3
}

/// <summary>How a contract was signed.</summary>
public enum SignatureMethod
{
    None = 0,
    /// <summary>One-time code to the client's cell, then accepted online.</summary>
    OnlineOtp = 1,
    /// <summary>Signed on paper; a scan uploaded by staff.</summary>
    UploadedSignedCopy = 2,
    /// <summary>Signed on the page the client's private link opens: typed name, ID number and a tick.</summary>
    EmailLink = 3
}

/// <summary>
/// The editable legal parts of a contract pack. The figures, parties and schedule are
/// generated from the loan; only the wording of these sections comes from a template.
/// </summary>
public enum ContractTemplateKind
{
    CreditAgreementTerms = 0,
    DebitOrderAuthorisation = 1,
    BudgetAcknowledgement = 2,
    CreditLifeDisclosure = 3,
    /// <summary>What the borrower declares on the face of the agreement, above the quote.</summary>
    BorrowerDeclarations = 4
}

/// <summary>How a message reaches the client.</summary>
public enum MessageChannel
{
    Sms = 0,
    Email = 1,
    /// <summary>A printed letter: registered mail or by hand.</summary>
    Letter = 2
}

public enum ClientMessageStatus
{
    /// <summary>Waiting for its time or the next allowed sending hours.</summary>
    Scheduled = 0,
    /// <summary>A field is empty, or the rules hold it (loan overdue for a birthday message). A person is alerted.</summary>
    Held = 1,
    /// <summary>SMS ready, but no SMS provider is connected yet.</summary>
    WaitingForProvider = 2,
    Sent = 3,
    Failed = 4,
    Cancelled = 5,
    /// <summary>A letter to print and post by registered mail or deliver by hand.</summary>
    ToPost = 6,
    Posted = 7,
    Delivered = 8,
    /// <summary>Must be checked by a person before it goes (the letter after a death).</summary>
    ToReview = 9
}

public enum MessageStatus
{
    /// <summary>Recorded in the outbox only - no provider is configured.</summary>
    Stubbed = 0,
    Sent = 1,
    Failed = 2
}

public enum BatchStatus { Draft = 0, Uploaded = 1, ReportRequested = 2, Successful = 3, SuccessfulWithErrors = 4, Unsuccessful = 5 }

// ---------------------------------------------------------------------------------------
// Credit origination
// ---------------------------------------------------------------------------------------

/// <summary>
/// Credit package tier. Pricing and limits hang off this - see <c>CreditPackage</c>.
/// The tier itself is just a label; every number that matters is configured per tenant.
/// </summary>
/// <summary>
/// The package kind. The first three keep their old numbers (Regular, Gold, Premium) so existing
/// packages become Short Term, Long Term and Business Loans without a data change.
/// </summary>
public enum CreditTier
{
    Regular = 0,
    Gold = 1,
    Premium = 2,
    VehicleAsset = 3,
    Home = 4
}

/// <summary>How interest runs by the day: a monthly rate over the days in each month, or a yearly rate over 365.</summary>
public enum InterestMethod { MonthlyByDays = 0, AnnualBy365 = 1 }

/// <summary>Why automatic collection messages and charges are stopped on a loan: a person takes over.</summary>
public enum CollectionHold { None = 0, DebtReview = 1, Dispute = 2, WithAttorneys = 3, Deceased = 4 }

/// <summary>A charge added to a loan by a person or an event, outside the schedule.</summary>
public enum LoanChargeKind { DefaultLetter = 0, CollectionCost = 1 }

/// <summary>
/// Loan lifecycle. A loan is quoted and only becomes collectable once it is disbursed and
/// carries an authenticated DebiCheck mandate.
/// </summary>
public enum LoanStatus
{
    /// <summary>Quoted but not submitted. Numbers may still change.</summary>
    Draft = 0,
    /// <summary>Submitted for credit decision. Affordability has been run.</summary>
    PendingApproval = 1,
    Approved = 2,
    Declined = 3,
    /// <summary>Money out the door. Collections run against the mandate.</summary>
    Disbursed = 4,
    Settled = 5,
    Cancelled = 6,
    WrittenOff = 7
}

/// <summary>Outcome of an NCA s78-81 affordability assessment.</summary>
public enum AffordabilityOutcome
{
    /// <summary>Discretionary income comfortably covers the instalment.</summary>
    Pass = 0,
    /// <summary>Covered, but with little headroom. Requires a human decision.</summary>
    Marginal = 1,
    /// <summary>Instalment exceeds discretionary income. The NCA forbids the advance.</summary>
    Fail = 2,
    /// <summary>Not enough income or expense data captured to assess.</summary>
    Insufficient = 3
}

/// <summary>
/// Review state of an uploaded supporting document. A loan cannot be raised until the
/// client's mandatory documents are Approved.
/// </summary>
public enum DocumentReviewStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2
}

/// <summary>
/// What a budget line is, for the NCA affordability test. Income is not a line kind: it is
/// captured once, on the Financial step, and never duplicated here.
/// </summary>
public enum BudgetLineKind
{
    /// <summary>A living expense. Tested against the Regulation 23A minimum as a whole.</summary>
    Expense = 1,

    /// <summary>
    /// An instalment to a credit provider. Deducted on top of living expenses, never in
    /// place of them: the Regulation 23A norm is a floor on living costs alone.
    /// </summary>
    DebtInstalment = 2,

    /// <summary>
    /// Taken off the salary before it is paid (tax, UIF, pension, payroll loans). Recorded to
    /// explain gross against net; never deducted from net pay a second time.
    /// </summary>
    PayslipDeduction = 3
}

/// <summary>How money for an instalment arrived, or was attempted.</summary>
public enum CollectionChannel
{
    /// <summary>A DebiCheck debit against the client's mandate.</summary>
    DebiCheck = 0,
    /// <summary>A Netcash Pay Now checkout (card, Instant EFT, PayShap and so on).</summary>
    PayNow = 1,
    /// <summary>Cash, EFT into the lender's account or anything else recorded by hand.</summary>
    Manual = 2,
    /// <summary>An ordinary debit order against a signed eMandate (Netcash TwoDay batch).</summary>
    DebitOrder = 3
}

public enum CollectionStatus
{
    /// <summary>Submitted to the bank; no result yet.</summary>
    Scheduled = 0,
    Successful = 1,
    /// <summary>Returned unpaid.</summary>
    Failed = 2,
    /// <summary>Recorded as received, then taken back - a recalled EFT, a payment captured in error.</summary>
    Reversed = 3
}

/// <summary>Why a debit came back unpaid, grouped for the dashboard. The bank's code is kept as well.</summary>
public enum CollectionFailureGroup
{
    InsufficientFunds = 0,
    /// <summary>The client stopped or disputed the debit.</summary>
    Disputed = 1,
    MandateCancelled = 2,
    Other = 3
}
