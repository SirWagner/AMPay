using AMPay.Domain.Enums;
using AMPay.Domain.Portal;

namespace AMPay.Infrastructure.Netcash;

/// <summary>One instalment to collect in a debit run.</summary>
public record CollectionLine(
    string AccountReference,
    decimal Amount,
    /// <summary>DebiCheck only: the mandate reference Netcash gave on authentication (field 249).</summary>
    string? MandateReference,
    int TrackingDays,
    // Debit order only: the account to debit.
    string? AccountName,
    string? BankAccountName,
    BankAccountType BankAccountType,
    string? BranchCode,
    string? BankAccountNumber);

/// <summary>
/// The two Netcash collection files, as Netcash's batch specification lays them out: "DebiCheck"
/// (reference, amount, tracking days, mandate reference) and "TwoDay" debit orders (reference,
/// names and bank account). Amounts in cents; the action date is in the header.
/// </summary>
public static class CollectionFile
{
    public const string DebiCheckInstruction = "DebiCheck";

    public static string DebiCheck(string serviceKey, string vendorKey, string batchName, DateTime actionDate, IEnumerable<CollectionLine> lines)
    {
        var file = new NifFileBuilder(serviceKey, vendorKey, DebiCheckInstruction, batchName, actionDate);
        foreach (var l in lines)
            file.AddTransaction(t => t
                .Set(NifField.AccountReference, NetcashReference.Clean(l.AccountReference))
                .SetAmount(NifField.Amount, l.Amount)
                .Set(NifField.TrackingDays, Math.Clamp(l.TrackingDays, 1, 10))
                .Set(NifField.MandateReference, Cut(l.MandateReference, 50)));
        return file.Build();
    }

    public static string DebitOrder(string serviceKey, string vendorKey, string batchName, DateTime actionDate, IEnumerable<CollectionLine> lines)
    {
        var file = new NifFileBuilder(serviceKey, vendorKey, NifInstruction.TwoDay, batchName, actionDate);
        foreach (var l in lines)
            file.AddTransaction(t => t
                .Set(NifField.AccountReference, NetcashReference.Clean(l.AccountReference))
                .Set(NifField.AccountName, Cut(Plain(l.AccountName), 20))
                .Set(NifField.BankingDetailType, 1)
                .Set(NifField.BankAccountName, Cut(Plain(l.BankAccountName), 15))
                .Set(NifField.BankAccountType, l.BankAccountType == BankAccountType.Savings ? 2 : 1)
                .Set(NifField.BranchCode, Digits(l.BranchCode).PadLeft(6, '0'))
                .Set(NifField.Filler, 0)
                .Set(NifField.AccountNumber, Digits(l.BankAccountNumber))
                .SetAmount(NifField.Amount, l.Amount));
        return file.Build();
    }

    /// <summary>Netcash strips quotes, ampersands, commas and the like; send only what it keeps.</summary>
    private static string Plain(string? s) =>
        new string((s ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || " -_.()/:".Contains(c)).ToArray()).Trim();

    private static string Digits(string? s) => new((s ?? "").Where(char.IsAsciiDigit).ToArray());
    private static string Cut(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];

    /// <summary>What a load report says, line by line. Only errors are listed.</summary>
    public record LoadReport(string Result, IReadOnlyList<(string Reference, string Message)> Errors);

    /// <summary>Netcash's upload report: "###BEGIN name RESULT ...", error lines "reference  Line :n  message", "###END".</summary>
    public static LoadReport ParseLoadReport(string text)
    {
        var lines = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var result = "";
        var errors = new List<(string, string)>();
        foreach (var line in lines)
        {
            var c = line.Split('\t');
            if (c[0] == "###BEGIN") result = c.Length > 2 ? c[2].Trim() : "";
            else if (c[0] == "###ERROR") errors.Add(("", string.Join(" ", c.Skip(1)).Trim()));
            else if (c[0] != "###END") errors.Add((c[0].Trim(), string.Join(" ", c.Skip(1).Where(x => !x.StartsWith("Line", StringComparison.OrdinalIgnoreCase))).Trim()));
        }
        return new LoadReport(result, errors);
    }
}
