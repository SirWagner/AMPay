using AMPay.Domain.Entities;
using AMPay.Domain.Enums;

namespace AMPay.Domain.Messaging;

/// <summary>
/// The texts from "LoanFlow client messages - letters and SMS" (26 December 2026): every lender
/// starts with these and may edit its own copy. Words in {curly brackets} are filled in.
/// </summary>
public static class MessageTemplateDefaults
{
    public record Def(string Code, MessageChannel Channel, string Name, string When, string? Heading, string Body);

    /// <summary>Late-payment messages: never on Sundays or public holidays, at most one SMS a day, checked again just before sending.</summary>
    public static readonly HashSet<string> LatePayment = new() { "C1", "C2", "C3", "C4", "C6", "L3", "L4", "L5" };

    /// <summary>Payment messages: never on Sundays or public holidays.</summary>
    public static readonly HashSet<string> Payment = new() { "B1", "B2", "B3", "B4", "C5", "C7", "L6", "L7", "L8" };

    /// <summary>Birthday and milestone messages: clients may turn them off; held while a loan is overdue.</summary>
    public static readonly HashSet<string> Milestone = new() { "D1", "D2", "D3", "D4", "D5", "D6", "L9", "L10" };

    /// <summary>Letters that may never go by SMS, WhatsApp or email: registered mail or by hand only.</summary>
    public static readonly HashSet<string> RegisteredOnly = new() { "L4", "L5" };

    public static readonly IReadOnlyList<Def> All = new[]
    {
        // ---- Applying and getting paid ----
        new Def("A1", MessageChannel.Sms, "Application received", "Straight after applying", null,
            "{LenderName}: Hi {FirstName}, we have received your loan application {LoanRef}. We will let you know the outcome. Questions? {LenderPhone}"),
        new Def("A2", MessageChannel.Sms, "Approved, ready to sign", "On approval", null,
            "{LenderName}: Hi {FirstName}, your loan {LoanRef} is approved. Please read the quote and agreement before you sign: {SignLink}"),
        new Def("A3", MessageChannel.Sms, "One-time code", "When the client opens the signing page", null,
            "{LenderName}: Your code to sign {LoanRef} is {OTP}. It lasts {OTPMinutes} minutes. Never share it. We will never phone to ask for it."),
        new Def("A4", MessageChannel.Sms, "Not approved", "On decline", null,
            "{LenderName}: Hi {FirstName}, we could not approve application {LoanRef}. You may ask us for the main reason in writing: {LenderPhone}"),
        new Def("A5", MessageChannel.Sms, "Loan paid out", "On payout", null,
            "{LenderName}: Hi {FirstName}, we have paid out loan {LoanRef}: {LoanAmount}. You repay {AmountDue} on {DueDate}. Queries: {LenderPhone}"),

        // ---- Payments and settlement ----
        new Def("B1", MessageChannel.Sms, "Payment reminder", "3 days before the due date", null,
            "{LenderName}: Hi {FirstName}, a reminder that {AmountDue} is due on {DueDate} for {LoanRef}. Need help? Call us before then: {LenderPhone}"),
        new Def("B2", MessageChannel.Sms, "Payment received", "When a payment is credited", null,
            "{LenderName}: Thank you {FirstName}. We received {PaymentAmount} on {PaymentDate} for {LoanRef}. Balance: {OutstandingBalance}."),
        new Def("B3", MessageChannel.Sms, "Settlement quote", "When the client asks to settle", null,
            "{LenderName}: Hi {FirstName}, to settle {LoanRef} on {SettlementDate} you pay {SettlementAmount}. Full quote sent to you. Queries: {LenderPhone}"),
        new Def("B4", MessageChannel.Sms, "Loan paid up", "When the balance reaches zero", null,
            "{LenderName}: Well done {FirstName}! Loan {LoanRef} is fully paid. Your paid-up letter is on its way. Thank you for keeping your word."),

        // ---- Late payments ----
        new Def("C1", MessageChannel.Sms, "Payment missed", "1 day after the due date", null,
            "{LenderName}: Hi {FirstName}, we have not received {AmountDue} due on {DueDate} for {LoanRef}. If you have paid, thank you. If not, call {LenderPhone}"),
        new Def("C2", MessageChannel.Sms, "Debit order failed", "When the bank returns the debit", null,
            "{LenderName}: Hi {FirstName}, your debit order for {LoanRef} did not go through. Please call {LenderPhone} to arrange payment."),
        new Def("C3", MessageChannel.Sms, "Offer of help", "5 days after the due date", null,
            "{LenderName}: Hi {FirstName}, {LoanRef} is still unpaid. If money is tight, talk to us. We can look at a payment plan: {LenderPhone}"),
        new Def("C4", MessageChannel.Sms, "Formal notice sent", "When letter L4 is posted or handed over", null,
            "{LenderName}: Hi {FirstName}, we have sent you an important letter about {LoanRef}. Please collect and read it. It explains your options. {LenderPhone}"),
        new Def("C5", MessageChannel.Sms, "Payment plan agreed", "When a plan is saved", null,
            "{LenderName}: Hi {FirstName}, your plan for {LoanRef} is set: {ArrangementCount} payments of {ArrangementAmount}, starting {ArrangementFirstDate}. Queries: {LenderPhone}"),
        new Def("C6", MessageChannel.Sms, "Payment plan missed", "1 day after a missed plan payment", null,
            "{LenderName}: Hi {FirstName}, we did not receive your plan payment of {ArrangementAmount} for {LoanRef}. Please call us today: {LenderPhone}"),
        new Def("C7", MessageChannel.Sms, "Back up to date", "When the overdue amount reaches zero", null,
            "{LenderName}: Thank you {FirstName}. Loan {LoanRef} is up to date again. We appreciate the effort you made."),

        // ---- Birthdays and milestones ----
        new Def("D1", MessageChannel.Sms, "Birthday", "On the birthday, 09:00", null,
            "Happy birthday, {FirstName}! Everyone at {LenderName} wishes you a wonderful day and a healthy, happy year ahead."),
        new Def("D2", MessageChannel.Sms, "First loan repaid", "1 day after B4, first loan only", null,
            "Congratulations, {FirstName}! You have fully repaid your first loan with {LenderName}. That is something to be proud of."),
        new Def("D3", MessageChannel.Sms, "On-time streak", "After 3 payments in a row on time", null,
            "Thank you, {FirstName}. That is 3 payments in a row on time. {LenderName} notices, and we appreciate it."),
        new Def("D4", MessageChannel.Sms, "Client anniversary", "Each year after the first payout", null,
            "Hi {FirstName}, today marks {ClientYears} since you joined {LenderName}. Thank you for trusting us."),
        new Def("D5", MessageChannel.Sms, "Year-end greeting", "15 December, or the next weekday", null,
            "Hi {FirstName}, thank you for being part of the {LenderName} family this year. We wish you a safe and restful festive season."),
        new Def("D6", MessageChannel.Sms, "New Year greeting", "First working day in January", null,
            "Happy New Year, {FirstName}! {LenderName} wishes you and your family good health and steady progress this year."),

        // ---- Letters ----
        new Def("L1", MessageChannel.Email, "Loan confirmation", "On payout. Email or post.",
            "Your loan {LoanRef}: what you need to know",
            "Dear {ClientFullName},\n\nThank you for choosing {LenderName}. We paid out your loan on {PayoutDate}, and we want you to have the main details in one place.\n\n• Amount borrowed: {LoanAmount}\n• Interest: {InterestRate}\n• Total to repay: {TotalRepayable}\n• Payment due: {AmountDue} on {DueDate}\n\nYou may pay early or settle in full at any time without a penalty. If you think you may miss a payment, please contact us before the due date, because we can usually do more to help at that point.\n\nYour signed agreement has the full terms. Phone {LenderPhone} or email {LenderEmail} if you would like another copy."),
        new Def("L2", MessageChannel.Email, "Application not approved", "On decline. Email or post.",
            "Your loan application {LoanRef}",
            "Dear {ClientFullName},\n\nThank you for applying to {LenderName}. We know you may have been counting on this loan, and we are sorry that we cannot approve it this time.\n\nYou have the right to ask us for the main reason in writing. If we relied on a negative credit bureau report, we will also give you the bureau's name and contact details, so that you can check your record and dispute anything that is wrong.\n\nTo ask for the reason: phone {LenderPhone} or email {LenderEmail}, and quote {LoanRef}."),
        new Def("L3", MessageChannel.Email, "Late payment reminder", "7 days after the due date. Email or post.",
            "Your payment on loan {LoanRef} is overdue",
            "Dear {ClientFullName},\n\nYour payment of {AmountDue} was due on {DueDate}, and we have not received it. If you have paid in the last few days, thank you, and please ignore this letter.\n\nOn {BalanceDate} the balance was {OutstandingBalance}. Interest is added each day and a monthly service fee may apply, so paying sooner will cost you less.\n\nIf you cannot pay the full amount now, please talk to us. We would rather agree on a plan you can manage than see the balance grow. Phone {LenderPhone} or email {LenderEmail}.\n\nHow to pay: {LenderBankDetails}. Use {LoanRef} as your reference."),
        new Def("L4", MessageChannel.Letter, "Default notice (section 129)", "10 business days after the due date. REGISTERED MAIL OR BY HAND ONLY.",
            "Notice in terms of section 129(1)(a) of the National Credit Act 34 of 2005: loan {LoanRef}",
            "Dear {ClientFullName},\n\nYou are in default under your credit agreement {LoanRef} with {LenderLegalName}. The payment due on {DueDate} has not been made in full.\n\nAmount overdue on {BalanceDate}: {OutstandingBalance}, made up as follows: {OverdueBreakdown}. Interest and permitted charges continue to be added, up to the limit in section 103(5) of the Act.\n\nWe would like to settle this with you without going to court. We propose that you refer the credit agreement to a debt counsellor, an alternative dispute resolution agent, a consumer court or an ombud with jurisdiction, so that any dispute can be resolved, or a plan can be agreed to bring your payments up to date.\n\nYou can:\n• pay the overdue amount: {LenderBankDetails}, reference {LoanRef}\n• contact us to agree on a payment plan: {LenderPhone} or {LenderEmail}\n• find a registered debt counsellor through the National Credit Regulator: 0860 627 627 or www.ncr.org.za\n• contact the National Financial Ombud Scheme: 0860 800 900 or www.nfosa.co.za\n\nPlease respond by {NoticeReplyDate}. If you do not respond to this notice within 10 business days of its delivery, or you reject these proposals, and you have been in default for at least 20 business days, we may approach a court to enforce the agreement.\n\nUntil the agreement is cancelled, you may put the default right by paying all overdue amounts, together with our permitted default administration charges and reasonable enforcement costs up to that time."),
        new Def("L5", MessageChannel.Letter, "Notice before credit bureau listing", "10 business days after the due date, separately from L4. Registered mail or by hand.",
            "Notice that we intend to report loan {LoanRef} to a credit bureau",
            "Dear {ClientFullName},\n\nLoan {LoanRef} has been overdue since {DueDate}, and the balance was {OutstandingBalance} on {BalanceDate}.\n\nIf the overdue amount is not paid, or a payment plan is not agreed, we intend to report to {BureauName} that this loan is in default. We will not do so before {ListingDate}, which gives you at least 20 business days' notice.\n\nThis matters because a default on your record can make it harder to get credit. You have the right to ask us for a copy of the information we intend to report, and to challenge anything that is not correct.\n\nPhone {LenderPhone} or email {LenderEmail} to pay, agree on a plan or dispute the information."),
        new Def("L6", MessageChannel.Email, "Payment plan confirmed", "When a plan is saved. Email or post.",
            "Your payment plan for loan {LoanRef}",
            "Dear {ClientFullName},\n\nThank you for contacting us. We are glad we could agree on a way forward.\n\nBalance on {BalanceDate}: {OutstandingBalance}\nYour payments: {ArrangementSchedule}\nHow to pay: {LenderBankDetails}, reference {LoanRef}\n\nThis plan does not create a new loan and we do not charge a new initiation fee for it. Interest and permitted charges may still be added under your agreement, so your last payment may differ slightly. We will confirm the final figure before it is due.\n\nIf something changes and you cannot make a payment, please tell us before the date. Phone {LenderPhone} or email {LenderEmail}."),
        new Def("L7", MessageChannel.Email, "Settlement quote", "When asked for, within 5 business days. Email, or as the client asks.",
            "Settlement amount for loan {LoanRef}",
            "Dear {ClientFullName},\n\nYou asked what it would cost to settle your loan. To settle in full on {SettlementDate}, please pay {SettlementAmount}.\n\nThis covers the unpaid principal, and interest, fees and insurance up to that date only. There is no early settlement penalty and no charge for this quote.\n\nThe quote is binding until {QuoteExpiryDate}. How to pay: {LenderBankDetails}, reference {LoanRef}.\n\nWe will send your paid-up letter once the payment is received."),
        new Def("L8", MessageChannel.Email, "Paid-up letter", "When the balance reaches zero. Email or post.",
            "Loan {LoanRef} is paid in full",
            "Dear {ClientFullName},\n\nCongratulations. We confirm that loan {LoanRef} for {LoanAmount}, paid out on {PayoutDate}, was paid in full on {PaidUpDate}. You owe nothing more on this loan.\n\nPlease keep this letter as proof of payment. If a debit order for this loan is still active at your bank, tell us at once so that we can stop it.\n\nThank you for honouring your agreement."),
        new Def("L9", MessageChannel.Email, "Birthday message", "On the birthday. Email.",
            "Happy birthday, {FirstName}!",
            "Dear {FirstName},\n\nEveryone at {LenderName} wishes you a very happy birthday. We hope the day brings you good company, good food and a few good surprises.\n\nThank you for being part of our community. We wish you health and happiness in the year ahead."),
        new Def("L10", MessageChannel.Email, "Client anniversary", "Each year after the first payout. Email.",
            "Thank you for {ClientYears} with {LenderName}",
            "Dear {FirstName},\n\nIt has been {ClientYears} since we paid out your first loan. Thank you for the trust you have placed in us.\n\nIf there is anything we could do better, we would like to hear it. Phone {LenderPhone} or email {LenderEmail}."),
        new Def("L11", MessageChannel.Email, "After a client has died", "When staff record a death. Checked by a person first.",
            "Loan {LoanRef}: {ClientFullName}",
            "Dear {ExecutorName},\n\nWe were very sorry to learn that {ClientFullName} has died. Please accept our condolences.\n\nWe have paused all payment messages and collection on loan {LoanRef}. You do not need to make any payment while we look into this.\n\nThe loan may be covered by credit life insurance with {InsurerName}. When you are ready, please send us a copy of the death certificate and proof that you represent the estate, and we will help with the claim. The insurer can be reached through {InsurerClaimContact}.\n\nThere is no need to deal with this today. When you are ready: phone {LenderPhone} or email {LenderEmail}.")
    };

    public static IEnumerable<MessageTemplate> For(Guid tenantId) => All.Select(d => new MessageTemplate
    {
        TenantId = tenantId, Code = d.Code, Channel = d.Channel, Name = d.Name, When = d.When, Heading = d.Heading, Body = d.Body
    });

    /// <summary>Letters close with "Yours faithfully" for the legal notices, "Kind regards" otherwise.</summary>
    public static string SignOff(string code) => RegisteredOnly.Contains(code) ? "Yours faithfully" : "Kind regards";
}

/// <summary>Fills {Field} placeholders and reports the ones that are empty: a message with an empty field is never sent.</summary>
public static class MessageFields
{
    private static readonly System.Text.RegularExpressions.Regex Placeholder = new(@"\{([A-Za-z]+)\}");

    public static (string Text, IReadOnlyList<string> Missing) Fill(string template, IReadOnlyDictionary<string, string?> values)
    {
        var missing = new List<string>();
        var text = Placeholder.Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) return v!;
            if (!missing.Contains(key)) missing.Add(key);
            return m.Value;
        });
        return (text, missing);
    }

    public static IEnumerable<string> Names(string template) =>
        Placeholder.Matches(template).Select(m => m.Groups[1].Value).Distinct();

    /// <summary>SMS parts: 160 characters in one, 153 per part when split (GSM-7); 70/67 when any character needs Unicode.</summary>
    public static int SmsParts(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var unicode = text.Any(c => c > 127 && "£¥èéùìòÇØøÅåΔ_ΦΓΛΩΠΨΣΘΞÆæßÉ¤¡ÄÖÑÜ§¿äöñüà€".IndexOf(c) < 0);
        int single = unicode ? 70 : 160, multi = unicode ? 67 : 153;
        return text.Length <= single ? 1 : (int)Math.Ceiling(text.Length / (double)multi);
    }
}
