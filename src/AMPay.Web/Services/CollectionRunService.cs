using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Netcash;
using AMPay.Domain.Reporting;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Netcash;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Services;

/// <summary>An instalment that falls due on the action date, and whether it can go in the run.</summary>
public record DueInstalment(
    Guid LoanId, string LoanNumber, string ClientName, Guid EntryId, int Number, DateTime DueDate, decimal Amount,
    Guid? MandateId, string? Reference, MandateType? Route, string? Problem);

/// <summary>
/// Debit runs: the instalments due on a day go to Netcash as a "DebiCheck" batch (approved
/// DebiCheck mandates) and a "TwoDay" debit-order batch (signed eMandates). Each debit is recorded
/// as with the bank; the load report removes what Netcash refused; results then go through the
/// loan ledger like any other payment.
/// </summary>
public class CollectionRunService
{
    private readonly AppDbContext _db;
    private readonly INetcashDebitOrderService _netcash;
    private readonly INetcashSecretStore _secrets;
    private readonly LoanLedgerService _ledger;

    public CollectionRunService(AppDbContext db, INetcashDebitOrderService netcash, INetcashSecretStore secrets, LoanLedgerService ledger)
    {
        _db = db;
        _netcash = netcash;
        _secrets = secrets;
        _ledger = ledger;
    }

    /// <summary>
    /// The first action date Netcash will still take: a TwoDay batch must be in by 23:59 two
    /// business days before, on a business day. The same lead is used for DebiCheck runs.
    /// </summary>
    public static DateTime EarliestActionDate(DateTime sastToday)
    {
        var d = sastToday.AddDays(1);
        while (!SaPublicHolidays.IsBusinessDay(d) || Sast.BusinessDaysBefore(d, 2) < sastToday) d = d.AddDays(1);
        return d;
    }

    public async Task<List<DueInstalment>> DueAsync(Guid tenantId, DateTime actionDate, CancellationToken ct = default)
    {
        var day = actionDate.Date;
        var rows = await _db.LoanScheduleEntries.AsNoTracking()
            .Where(e => e.DueDate.Date == day && e.PaidAmount < e.InstalmentTotal &&
                        e.Loan!.TenantId == tenantId && e.Loan.Status == LoanStatus.Disbursed)
            .Select(e => new
            {
                e.Id, e.InstalmentNumber, e.DueDate, Owing = e.InstalmentTotal - e.PaidAmount,
                e.LoanId, e.Loan!.LoanNumber, Client = e.Loan.Client!.FirstName + " " + e.Loan.Client.Surname,
                Mandate = e.Loan.Mandate,
                Pending = _db.LoanCollections.Any(c => c.ScheduleEntryId == e.Id &&
                    (c.Channel == CollectionChannel.DebiCheck || c.Channel == CollectionChannel.DebitOrder) &&
                    (c.Status == CollectionStatus.Scheduled || c.Status == CollectionStatus.Successful))
            })
            .OrderBy(x => x.LoanNumber).ToListAsync(ct);

        return rows.Select(r =>
        {
            var m = r.Mandate;
            var problem = r.Pending ? "Already in a debit run."
                : m is null ? "No debit order on this loan."
                : m.Status != MandateStatus.Authenticated ? $"The debit order is not approved ({m.Status})."
                : m.MandateType != MandateType.NetcashEMandate && (m.MandateReference ?? m.ContractReference) is null ? "The DebiCheck mandate has no reference from Netcash."
                : null;
            return new DueInstalment(r.LoanId, r.LoanNumber, r.Client, r.Id, r.InstalmentNumber, r.DueDate, r.Owing,
                m?.Id, m?.AccountReference, m?.MandateType, problem);
        }).ToList();
    }

    /// <summary>Builds and uploads the day's runs. Returns what happened, for the person on screen.</summary>
    public async Task<List<string>> CreateRunAsync(Guid tenantId, DateTime actionDate, string? userId, CancellationToken ct = default)
    {
        var day = actionDate.Date;
        if (day < EarliestActionDate(Sast.DateOf(DateTime.UtcNow)))
            return new() { $"Too late for {day:d MMM}: Netcash needs a run two business days before. The earliest date now is {EarliestActionDate(Sast.DateOf(DateTime.UtcNow)):d MMM yyyy}." };

        if (!SaPublicHolidays.IsBusinessDay(day))
            return new() { $"{day:ddd d MMM} is not a business day, and banks do not debit on it. Choose a business day." };

        var due = (await DueAsync(tenantId, day, ct)).Where(d => d.Problem is null).ToList();
        if (due.Count == 0) return new() { "Nothing to collect on that date." };

        var key = await EMandateChecker.KeyAsync(_db, _secrets, tenantId, ct);
        if (key is null) return new() { "This business's Netcash debit order key is not loaded." };
        var vendor = await _secrets.GetSoftwareVendorKeyAsync(ct);

        var mandates = await _db.Mandates.AsNoTracking().Include(m => m.BankAccount)
            .Where(m => due.Select(d => d.MandateId).Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);

        var outcome = new List<string>();
        foreach (var group in due.GroupBy(d => d.Route == MandateType.NetcashEMandate))
        {
            var debitOrder = group.Key;
            var lines = group.Select(d =>
            {
                var m = mandates[d.MandateId!.Value];
                return (d, line: new CollectionLine(m.AccountReference, d.Amount, m.MandateReference ?? m.ContractReference, m.TrackingDays,
                    d.ClientName, m.BankAccount?.AccountHolderName ?? d.ClientName, m.BankAccount?.AccountType ?? BankAccountType.Cheque,
                    m.BankAccount?.BranchCode, m.BankAccount?.AccountNumber));
            }).ToList();

            var name = $"AMPay {(debitOrder ? "DO" : "DC")} {day:yyyyMMdd}";
            var file = debitOrder
                ? CollectionFile.DebitOrder(key, vendor, name, day, lines.Select(x => x.line))
                : CollectionFile.DebiCheck(key, vendor, name, day, lines.Select(x => x.line));

            var batch = new NetcashBatch
            {
                TenantId = tenantId, BatchName = name, Instruction = debitOrder ? NifInstruction.TwoDay : CollectionFile.DebiCheckInstruction,
                ServiceId = NetcashServiceId.DebitOrders, ActionDate = day, TransactionCount = lines.Count,
                TotalAmountCents = lines.Sum(x => NifFileBuilder.ToCents(x.line.Amount)), CreatedByUserId = userId
            };
            _db.NetcashBatches.Add(batch);

            var upload = await _netcash.UploadCollectionBatchAsync(key, file, ct);
            if (!upload.Success)
            {
                batch.Status = BatchStatus.Unsuccessful;
                batch.LoadReportResult = upload.Message;
                await _db.SaveChangesAsync(ct);
                outcome.Add($"{name}: not sent. {upload.Message}");
                continue;
            }

            batch.Status = BatchStatus.Uploaded;
            batch.FileToken = upload.Data;
            batch.UploadedUtc = DateTime.UtcNow;
            foreach (var (d, line) in lines)
                _db.LoanCollections.Add(new LoanCollection
                {
                    TenantId = tenantId, LoanId = d.LoanId, ScheduleEntryId = d.EntryId, NetcashBatchId = batch.Id,
                    Channel = debitOrder ? CollectionChannel.DebitOrder : CollectionChannel.DebiCheck,
                    ActionDate = day, Amount = d.Amount, Status = CollectionStatus.Scheduled,
                    ExternalReference = line.AccountReference, CreatedByUserId = userId
                });
            await _db.SaveChangesAsync(ct);
            outcome.Add($"{name}: {lines.Count} debit(s), R {lines.Sum(x => x.line.Amount):N2}, sent to Netcash. Get the load report in a minute.");
        }
        return outcome;
    }

    /// <summary>Reads Netcash's load report; debits it refused are taken out of the run.</summary>
    public async Task<string> ReportAsync(Guid batchId, CancellationToken ct = default)
    {
        var batch = await _db.NetcashBatches.Include(b => b.Errors).FirstAsync(b => b.Id == batchId, ct);
        if (batch.FileToken is null) return "This run was never accepted by Netcash.";
        var key = await EMandateChecker.KeyAsync(_db, _secrets, batch.TenantId, ct) ?? "";

        var result = await _netcash.GetLoadReportAsync(key, batch.FileToken, ct);
        if (!result.Success) return result.Message ?? "No load report yet.";

        var report = CollectionFile.ParseLoadReport(result.Data!);
        batch.LoadReport = result.Data!.Length > 4000 ? result.Data[..4000] : result.Data;
        batch.LoadReportResult = report.Result;
        batch.ReportRetrievedUtc = DateTime.UtcNow;
        batch.Status = report.Result.ToUpperInvariant() switch
        {
            "SUCCESSFUL" => BatchStatus.Successful,
            "UNSUCCESSFUL" => BatchStatus.Unsuccessful,
            _ => BatchStatus.SuccessfulWithErrors
        };

        _db.NetcashBatchErrors.RemoveRange(batch.Errors);
        foreach (var (reference, message) in report.Errors)
            _db.NetcashBatchErrors.Add(new NetcashBatchError { BatchId = batch.Id, UniqueReference = reference, Message = message.Length > 500 ? message[..500] : message });

        // Refused lines never reach a bank: they are not debits, so they leave the ledger.
        var scheduled = await _db.LoanCollections.Where(c => c.NetcashBatchId == batch.Id && c.Status == CollectionStatus.Scheduled).ToListAsync(ct);
        var refused = batch.Status == BatchStatus.Unsuccessful
            ? scheduled
            : scheduled.Where(c => report.Errors.Any(e => e.Reference.Length > 0 && string.Equals(e.Reference, c.ExternalReference, StringComparison.OrdinalIgnoreCase))).ToList();
        _db.LoanCollections.RemoveRange(refused);
        await _db.SaveChangesAsync(ct);

        return $"{batch.BatchName}: {report.Result}" + (report.Errors.Count == 0 ? "." : $", {report.Errors.Count} line(s) refused and taken out of the run.");
    }

    /// <summary>After the action date: every debit is paid unless given an unpaid code.</summary>
    public async Task<string> RecordResultsAsync(Guid batchId, IReadOnlyDictionary<Guid, string?> unpaidCodes, CancellationToken ct = default)
    {
        var batch = await _db.NetcashBatches.AsNoTracking().FirstAsync(b => b.Id == batchId, ct);
        var rows = await _db.LoanCollections.AsNoTracking().Include(c => c.Loan).ThenInclude(l => l!.Mandate)
            .Where(c => c.NetcashBatchId == batchId && c.Status == CollectionStatus.Scheduled).ToListAsync(ct);
        if (rows.Count == 0) return "Nothing in this run is waiting for a result.";

        var results = rows.Where(c => c.Loan?.Mandate is not null).Select(c =>
        {
            var code = unpaidCodes.TryGetValue(c.Id, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            return new DebitResult(c.Loan!.Mandate!.AccountReference, c.ActionDate, c.Amount, code is null, code, c.ExternalReference, batchId);
        }).ToList();

        var summary = await _ledger.ImportDebitResultsAsync(batch.TenantId, results, ct);
        var unpaid = results.Count(r => !r.Successful);
        return $"{batch.BatchName}: {results.Count - unpaid} paid, {unpaid} unpaid recorded." +
               (summary.Unmatched.Count > 0 ? " Not matched: " + string.Join("; ", summary.Unmatched) : "");
    }
}
