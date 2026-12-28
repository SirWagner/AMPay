using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Credit;
using AMPay.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Services;

/// <summary>
/// Works out which client messages are due today ("LoanFlow client messages", section 4) and
/// queues them. Each has a key, so running it again queues nothing twice. Only lenders that have
/// turned automatic messages on, and only events on or after the day they did.
/// </summary>
public class ClientMessagePlanner
{
    private readonly AppDbContext _db;
    private readonly ClientMessageService _messages;

    public ClientMessagePlanner(AppDbContext db, ClientMessageService messages)
    {
        _db = db;
        _messages = messages;
    }

    private static string K(DateTime d) => d.ToString("yyyyMMdd");

    public async Task<int> PlanAsync(DateTime utcNow, CancellationToken ct = default)
    {
        var today = Sast.DateOf(utcNow);
        var queued = 0;
        var tenants = await _db.Tenants.AsNoTracking().Where(t => t.AutoMessagesOn && !t.IsPlatformOwner).ToListAsync(ct);

        foreach (var t in tenants)
        {
            var from = (t.AutoMessagesFrom ?? today).Date;
            var fromUtc = Sast.StartUtc(from);
            var recentUtc = Sast.StartUtc(today.AddDays(-3));
            var since = fromUtc > recentUtc ? fromUtc : recentUtc;

            async Task Q(Guid clientId, Guid? loanId, string code, string key, IDictionary<string, string?>? extra = null)
            {
                if (await _messages.QueueAsync(clientId, loanId, code, key, extra, null, ct) is not null) queued++;
            }

            // ---- Applying and getting paid
            foreach (var l in await _db.Loans.AsNoTracking().Where(l => l.TenantId == t.Id && l.CreatedUtc >= since).ToListAsync(ct))
                await Q(l.ClientId, l.Id, "A1", $"A1:{l.Id}");
            foreach (var l in await _db.Loans.AsNoTracking().Where(l => l.TenantId == t.Id && l.Status == LoanStatus.Declined && l.DecidedUtc >= since).ToListAsync(ct))
            {
                await Q(l.ClientId, l.Id, "A4", $"A4:{l.Id}");
                await Q(l.ClientId, l.Id, "L2", $"L2:{l.Id}");
            }
            foreach (var l in await _db.Loans.AsNoTracking().Where(l => l.TenantId == t.Id && l.DisbursedUtc >= since).ToListAsync(ct))
            {
                await Q(l.ClientId, l.Id, "A5", $"A5:{l.Id}");
                await Q(l.ClientId, l.Id, "L1", $"L1:{l.Id}");
            }

            // ---- Payments received, settlement quotes, loans paid up
            foreach (var c in await _db.LoanCollections.AsNoTracking().Include(c => c.Loan)
                         .Where(c => c.TenantId == t.Id && c.Status == CollectionStatus.Successful && c.ReceivedUtc >= since).ToListAsync(ct))
                await Q(c.Loan!.ClientId, c.LoanId, "B2", $"B2:{c.Id}", new Dictionary<string, string?>
                {
                    ["PaymentAmount"] = ClientMessageService.Money(c.Amount),
                    ["PaymentDate"] = ClientMessageService.Day(Sast.DateOf(c.ReceivedUtc!.Value))
                });
            foreach (var s in await _db.SettlementQuotes.AsNoTracking()
                         .Where(s => s.TenantId == t.Id && s.Status == SettlementQuoteStatus.Issued && s.IssuedUtc >= since).ToListAsync(ct))
                await Q(s.ClientId, s.LoanId, "B3", $"B3:{s.Id}", new Dictionary<string, string?>
                {
                    ["SettlementDate"] = ClientMessageService.Day(s.SettlementDate),
                    ["SettlementAmount"] = ClientMessageService.Money(s.SettlementAmount),
                    ["QuoteExpiryDate"] = ClientMessageService.Day(s.ExpiresOn)
                });

            var settled = await _db.Loans.AsNoTracking().Where(l => l.TenantId == t.Id && l.Status == LoanStatus.Settled &&
                l.Collections.Any(c => c.Status == CollectionStatus.Successful && c.ReceivedUtc >= Sast.StartUtc(today.AddDays(-7)) && c.ReceivedUtc >= fromUtc))
                .ToListAsync(ct);
            foreach (var l in settled)
            {
                await Q(l.ClientId, l.Id, "B4", $"B4:{l.Id}");
                await Q(l.ClientId, l.Id, "L8", $"L8:{l.Id}");
                var settledBefore = await _db.Loans.CountAsync(o => o.ClientId == l.ClientId && o.Status == LoanStatus.Settled, ct);
                var b4 = await _db.ClientMessages.AsNoTracking().FirstOrDefaultAsync(m => m.TenantId == t.Id && m.DedupeKey == $"B4:{l.Id}", ct);
                if (settledBefore == 1 && b4?.SentUtc is { } sent && Sast.DateOf(sent) < today)
                    await Q(l.ClientId, l.Id, "D2", $"D2:{l.ClientId}");
            }

            // ---- Loans being collected: reminders, late payments, notices, back up to date, on-time streaks
            var book = await _db.Loans.Include(l => l.Schedule).Include(l => l.Collections)
                .Where(l => l.TenantId == t.Id && l.Status == LoanStatus.Disbursed).ToListAsync(ct);
            var charges = await _db.LoanCharges.AsNoTracking().Where(c => c.TenantId == t.Id).ToListAsync(ct);
            var rules = LoanAccounts.RulesFor(t);

            foreach (var l in book)
            {
                var v = LoanAccounts.For(l, charges.Where(c => c.LoanId == l.Id), rules, today);
                var held = l.CollectionHold != CollectionHold.None;

                if (!held && v.NextDue is { } next && next.DueDate.Date >= from &&
                    today >= next.DueDate.Date.AddDays(-t.ReminderDaysBefore) && today < next.DueDate.Date)
                    await Q(l.ClientId, l.Id, "B1", $"B1:{l.Id}:{K(next.DueDate)}");

                if (!held && v.OldestMissed is { } missed && missed.DueDate.Date >= from && v.Overdue > 0.005m)
                {
                    var due = missed.DueDate.Date;
                    var days = (today - due).Days;
                    var failed = l.Collections.Any(c => c.ScheduleEntryId == missed.Id && c.Status == CollectionStatus.Failed);
                    if (failed || days >= t.MissedDaysAfter) await Q(l.ClientId, l.Id, failed ? "C2" : "C1", $"C1:{l.Id}:{K(due)}");
                    if (days >= t.HelpDaysAfter) await Q(l.ClientId, l.Id, "C3", $"C3:{l.Id}:{K(due)}");
                    if (days >= t.LateLetterDaysAfter) await Q(l.ClientId, l.Id, "L3", $"L3:{l.Id}:{K(due)}");
                    if (today >= SaPublicHolidays.AddBusinessDays(due, t.DefaultNoticeBusinessDaysAfter))
                    {
                        var reply = SaPublicHolidays.AddBusinessDays(today, 10 + 5);
                        var listing = SaPublicHolidays.AddBusinessDays(today, 20 + 5);
                        var extra = new Dictionary<string, string?>
                        {
                            ["NoticeReplyDate"] = ClientMessageService.Day(reply),
                            ["ListingDate"] = ClientMessageService.Day(listing)
                        };
                        await Q(l.ClientId, l.Id, "L4", $"L4:{l.Id}:{K(due)}", extra);
                        await Q(l.ClientId, l.Id, "L5", $"L5:{l.Id}:{K(due)}", extra);
                    }
                }

                // Back up to date after a missed-payment message went.
                if (v.Overdue <= 0.005m)
                {
                    var prefix = $"C1:{l.Id}:";
                    var lateKeys = await _db.ClientMessages.AsNoTracking()
                        .Where(m => m.TenantId == t.Id && m.DedupeKey.StartsWith(prefix) && m.SentUtc != null)
                        .Select(m => m.DedupeKey).ToListAsync(ct);
                    foreach (var k in lateKeys)
                        await Q(l.ClientId, l.Id, "C7", "C7" + k[2..]);
                }

                // Three payments in a row on time (and every three after).
                var pastRows = l.Schedule.Where(r => r.DueDate.Date < today).OrderBy(r => r.InstalmentNumber).ToList();
                var streak = 0;
                foreach (var r in pastRows)
                    streak = r.PaidUtc is { } p && Sast.DateOf(p) <= r.DueDate.Date && r.PaidAmount >= r.InstalmentTotal - 0.005m ? streak + 1 : 0;
                if (streak > 0 && streak % 3 == 0 && pastRows[^1].DueDate.Date >= from && pastRows[^1].DueDate.Date >= today.AddDays(-5))
                    await Q(l.ClientId, l.Id, "D3", $"D3:{l.Id}:{K(pastRows[^1].DueDate)}");
            }

            // ---- Birthdays, anniversaries, year-end and New Year (clients who have borrowed)
            var clients = await _db.Clients.AsNoTracking()
                .Where(c => c.TenantId == t.Id && c.DeceasedOn == null && !c.MilestoneMessagesOff &&
                            _db.Loans.Any(l => l.ClientId == c.Id && l.DisbursedUtc != null))
                .Select(c => new
                {
                    c.Id, c.DateOfBirth,
                    FirstPayout = _db.Loans.Where(l => l.ClientId == c.Id && l.DisbursedUtc != null).Min(l => l.DisbursedUtc),
                    Active = _db.Loans.Any(l => l.ClientId == c.Id && l.Status == LoanStatus.Disbursed)
                }).ToListAsync(ct);

            var yearEnd = new DateTime(today.Year, 12, 15);
            while (yearEnd.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) yearEnd = yearEnd.AddDays(1);
            var newYear = new DateTime(today.Year, 1, 1);
            while (!SaPublicHolidays.IsBusinessDay(newYear)) newYear = newYear.AddDays(1);

            foreach (var c in clients)
            {
                if (c.DateOfBirth is { } dob && dob.Month == today.Month && dob.Day == today.Day)
                {
                    await Q(c.Id, null, "D1", $"D1:{c.Id}:{today.Year}");
                    await Q(c.Id, null, "L9", $"L9:{c.Id}:{today.Year}");
                }
                if (c.FirstPayout is { } fp)
                {
                    var first = Sast.DateOf(fp);
                    if (first.Month == today.Month && first.Day == today.Day && first.Year < today.Year)
                    {
                        await Q(c.Id, null, "D4", $"D4:{c.Id}:{today.Year}");
                        await Q(c.Id, null, "L10", $"L10:{c.Id}:{today.Year}");
                    }
                }
                if (c.Active && today == yearEnd) await Q(c.Id, null, "D5", $"D5:{c.Id}:{today.Year}");
                if (c.Active && today == newYear) await Q(c.Id, null, "D6", $"D6:{c.Id}:{today.Year}");
            }

            await _db.SaveChangesAsync(ct);
        }
        return queued;
    }
}

/// <summary>Plans client messages each hour and sends what is due every 15 minutes.</summary>
public class ClientMessageDispatcher : BackgroundService
{
    public const string Setting = "ClientMessages:Timer";

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ClientMessageDispatcher> _log;

    public ClientMessageDispatcher(IServiceScopeFactory scopes, ILogger<ClientMessageDispatcher> log)
    {
        _scopes = scopes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        var lastPlan = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var now = DateTime.UtcNow;
                if (now - lastPlan >= TimeSpan.FromHours(1))
                {
                    var queued = await scope.ServiceProvider.GetRequiredService<ClientMessagePlanner>().PlanAsync(now, stoppingToken);
                    if (queued > 0) _log.LogInformation("Queued {Count} client message(s).", queued);
                    lastPlan = now;
                }
                var sent = await scope.ServiceProvider.GetRequiredService<ClientMessageService>().DeliverDueAsync(now, stoppingToken);
                if (sent > 0) _log.LogInformation("Sent {Count} client message(s).", sent);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Client messages run failed.");
            }
            await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
        }
    }
}
