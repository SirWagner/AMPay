using AMPay.Domain.Enums;
using AMPay.Domain.Reporting;

namespace AMPay.Domain.Messaging;

/// <summary>
/// When a client message may go ("LoanFlow client messages", section 3): Monday to Friday
/// 08:00-19:00, Saturday 09:00-13:00. No payment or late-payment message on a Sunday or public
/// holiday. The signing code goes at any time; a birthday message may go on a Sunday or holiday.
/// </summary>
public static class MessageRules
{
    /// <summary>Messages that may go at any hour: the one-time signing code.</summary>
    public static bool AnyTime(string code) => code == "A3";

    /// <summary>Birthday messages may go on Sundays and public holidays (in the normal hours).</summary>
    public static bool SundayAllowed(string code) => code is "D1" or "L9";

    /// <summary>The legal limits that no setting can shorten.</summary>
    public const int LegalActionBusinessDaysAfterDefault = 20;
    public const int LegalActionBusinessDaysAfterNotice = 10;
    public const int ListingBusinessDaysAfterNotice = 20;

    /// <summary>True when the message may go at this SAST moment.</summary>
    public static bool MaySendAt(string code, DateTime sastNow)
    {
        if (AnyTime(code)) return true;
        var day = sastNow.Date;
        var restDay = day.DayOfWeek == DayOfWeek.Sunday || SaPublicHolidays.IsHoliday(day);
        if (restDay && !SundayAllowed(code)) return false;

        var t = sastNow.TimeOfDay;
        if (day.DayOfWeek == DayOfWeek.Saturday) return t >= TimeSpan.FromHours(9) && t < TimeSpan.FromHours(13);
        if (restDay) return t >= TimeSpan.FromHours(9) && t < TimeSpan.FromHours(13);
        return t >= TimeSpan.FromHours(8) && t < TimeSpan.FromHours(19);
    }

    /// <summary>The first moment at or after <paramref name="sastNow"/> when the message may go (searched in 15-minute steps).</summary>
    public static DateTime NextSendTime(string code, DateTime sastNow)
    {
        var t = sastNow;
        for (var i = 0; i < 4 * 24 * 14; i++)
        {
            if (MaySendAt(code, t)) return t;
            t = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute / 15 * 15, 0).AddMinutes(15);
        }
        return t;
    }

    /// <summary>Late-payment and payment messages stop while the loan is under debt review, disputed, with attorneys, or the client has died.</summary>
    public static bool StoppedByHold(string code, CollectionHold hold) =>
        hold != CollectionHold.None &&
        (MessageTemplateDefaults.LatePayment.Contains(code) || MessageTemplateDefaults.Payment.Contains(code) || code is "C5" or "C6" or "L6");

    /// <summary>
    /// The earliest day legal action may start: at least 20 business days after the default and at
    /// least 10 business days after the default notice (L4) was delivered. Null until delivered.
    /// </summary>
    public static DateTime? EarliestLegalAction(DateTime? defaultFrom, DateTime? noticeDelivered)
    {
        if (defaultFrom is null || noticeDelivered is null) return null;
        var a = SaPublicHolidays.AddBusinessDays(defaultFrom.Value.Date, LegalActionBusinessDaysAfterDefault);
        var b = SaPublicHolidays.AddBusinessDays(noticeDelivered.Value.Date, LegalActionBusinessDaysAfterNotice);
        return a > b ? a : b;
    }

    /// <summary>The earliest day the default may be reported to a bureau: 20 business days after L5 was delivered.</summary>
    public static DateTime? EarliestListing(DateTime? listingNoticeDelivered) =>
        listingNoticeDelivered is null ? null : SaPublicHolidays.AddBusinessDays(listingNoticeDelivered.Value.Date, ListingBusinessDaysAfterNotice);
}
