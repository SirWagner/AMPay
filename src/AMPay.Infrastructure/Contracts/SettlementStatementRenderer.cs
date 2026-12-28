using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;
using static AMPay.Domain.Contracts.ContractFormat;

namespace AMPay.Infrastructure.Contracts;

/// <summary>What a settlement statement prints, beyond the locked quote itself.</summary>
public record SettlementStatementView(
    SettlementQuote Quote,
    string LoanNumber,
    string ClientNumber,
    string ClientName,
    string IdNumber,
    string LenderRegisteredName,
    string? LenderTradingName,
    string? LenderPhysicalAddress,
    string? LenderPostalAddress,
    string? LenderPhone,
    string? LenderEmail,
    string? NcrNumber,
    DateTime? StartDate,
    DateTime? EndDate,
    string Frequency,
    string? PayLink,
    byte[]? Logo);

/// <summary>The settlement statement as a PDF, laid out like the lender's existing statement.</summary>
public static class SettlementStatementRenderer
{
    private static readonly Color Ink = new(0x1F, 0x29, 0x37);
    private static readonly Color Muted = new(0x6B, 0x72, 0x80);
    private static readonly Color Rule = new(0xD1, 0xD5, 0xDB);
    private static readonly Color Band = new(0xF3, 0xF4, 0xF6);
    private static readonly Color Brand = new(0x1E, 0x36, 0x74);
    private static readonly object FontLock = new();

    public static byte[] Render(SettlementStatementView v)
    {
        lock (FontLock) { GlobalFontSettings.FontResolver ??= new ContractFontResolver(); }
        var q = v.Quote;

        var doc = new Document();
        doc.Info.Title = $"Settlement statement {q.Reference}";
        doc.Info.Author = v.LenderRegisteredName;
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = "Arial";
        normal.Font.Size = 9;
        normal.Font.Color = Ink;
        normal.ParagraphFormat.SpaceAfter = Unit.FromPoint(3);
        var h2 = doc.Styles[StyleNames.Heading2]!;
        h2.Font.Size = 10.5; h2.Font.Bold = true; h2.Font.Color = Brand;
        h2.ParagraphFormat.SpaceBefore = Unit.FromPoint(12);
        h2.ParagraphFormat.SpaceAfter = Unit.FromPoint(4);
        h2.ParagraphFormat.KeepWithNext = true;

        var sec = doc.AddSection();
        sec.PageSetup.PageWidth = Unit.FromMillimeter(210);
        sec.PageSetup.PageHeight = Unit.FromMillimeter(297);
        sec.PageSetup.TopMargin = Unit.FromCentimeter(1.6);
        sec.PageSetup.BottomMargin = Unit.FromCentimeter(1.8);
        sec.PageSetup.LeftMargin = Unit.FromCentimeter(1.8);
        sec.PageSetup.RightMargin = Unit.FromCentimeter(1.8);

        var foot = sec.Footers.Primary.AddParagraph();
        foot.Format.Font.Size = 7; foot.Format.Font.Color = Muted;
        foot.AddText($"{v.LenderRegisteredName}   |   Settlement statement {q.Reference}   |   Issued {SastTime(q.IssuedUtc)}   |   Page ");
        foot.AddPageField(); foot.AddText(" of "); foot.AddNumPagesField();

        if (IsImage(v.Logo))
        {
            var lp = sec.AddParagraph();
            lp.Format.SpaceAfter = Unit.FromMillimeter(3);
            var img = lp.AddImage("base64:" + Convert.ToBase64String(v.Logo!));
            img.LockAspectRatio = true;
            img.Height = Unit.FromCentimeter(1.6);
        }

        var title = sec.AddParagraph($"Statement of settlement amount as at {Date(q.SettlementDate)}");
        title.Format.Font.Size = 14; title.Format.Font.Bold = true; title.Format.Font.Color = Brand;
        var sub = sec.AddParagraph($"Reference {q.Reference}   ·   Issued {SastTime(q.IssuedUtc)}");
        sub.Format.Font.Color = Muted;

        sec.AddParagraph("Client", StyleNames.Heading2);
        Pairs(sec, new[]
        {
            ("Client number", v.ClientNumber),
            ("Client name", v.ClientName),
            ("ID number", MaskId(v.IdNumber)),
            ("Loan number", v.LoanNumber)
        });

        sec.AddParagraph("Credit provider", StyleNames.Heading2);
        Pairs(sec, new[]
        {
            ("Name", v.LenderTradingName is null || v.LenderTradingName == v.LenderRegisteredName
                ? v.LenderRegisteredName : $"{v.LenderRegisteredName} t/a {v.LenderTradingName}"),
            ("Physical address", v.LenderPhysicalAddress ?? ""),
            ("Postal address", v.LenderPostalAddress ?? ""),
            ("Telephone", v.LenderPhone ?? ""),
            ("Email", v.LenderEmail ?? ""),
            ("NCR registration number", v.NcrNumber ?? "")
        });

        // The figure that matters, before the detail.
        var box = sec.AddTable();
        box.Borders.Color = Brand; box.Borders.Width = 1;
        box.AddColumn(Unit.FromCentimeter(11.4)); box.AddColumn(Unit.FromCentimeter(6));
        var br = box.AddRow(); br.Shading.Color = Band; br.TopPadding = 6; br.BottomPadding = 6;
        var bl = br.Cells[0].AddParagraph($"Settlement amount - pay by {Date(q.ExpiresOn)}");
        bl.Format.Font.Bold = true; bl.Format.Font.Size = 11;
        var bv = br.Cells[1].AddParagraph(Money(q.SettlementAmount));
        bv.Format.Font.Bold = true; bv.Format.Font.Size = 13; bv.Format.Alignment = ParagraphAlignment.Right;
        sec.AddParagraph().Format.SpaceAfter = 2;

        sec.AddParagraph("Outstanding loan agreement", StyleNames.Heading2);
        var t = sec.AddTable();
        Grid(t, new[] { 2.6, 2.6, 2.4, 2.6, 2.6, 2.4, 2.2 });
        Header(t, "Principal debt", "Annual interest", "Start date", "End date", "Frequency", "Instalments", "Remaining");
        Row(t, false, Money(q.AmountLent), Percent(q.AnnualInterestRate / 100m, 1),
            v.StartDate is { } s ? Date(s) : "", v.EndDate is { } e ? Date(e) : "", v.Frequency,
            q.InstalmentsTotal.ToString(), q.InstalmentsRemaining.ToString());

        sec.AddParagraph($"Statement of settlement amount on {Date(q.SettlementDate)}", StyleNames.Heading2);
        var m = sec.AddTable();
        Grid(m, new[] { 13.0, 4.4 });
        Header(m, "Description", "Amount");
        Line(m, "Opening balance (amount lent)", q.AmountLent);
        Line(m, "Fees levied (initiation and service fees, VAT)", q.FeesLevied);
        Line(m, "Interest accrued", q.InterestAccrued);
        Line(m, "Insurance costs levied", q.InsuranceLevied);
        Line(m, "Collection costs levied", q.CollectionCosts);
        Line(m, "Default administration costs levied", q.DefaultAdministrationCosts);
        Line(m, "Legal fees levied", q.LegalFees);
        Line(m, "Less: payments received", -q.PaymentsReceived);
        Line(m, "Outstanding balance", q.OutstandingBalance, bold: true);
        Line(m, $"Chargeable interest to {Date(q.SettlementDate)}", q.ChargeableInterest);
        Line(m, "Chargeable fees and insurance for the current period", q.ChargeableFees);
        Line(m, "Settlement amount", q.SettlementAmount, bold: true);

        var note = sec.AddParagraph(
            "In terms of section 125 of the National Credit Act you may settle at any time without notice or penalty. " +
            "The amount is the unpaid principal plus interest, fees and charges up to the settlement date; no interest or " +
            "service fee is charged for any period after it. This amount is binding on the credit provider until the " +
            $"pay-by date. Arrears included above: {Money(q.ArrearsAmount)}.");
        note.Format.Font.Size = 8; note.Format.Font.Color = Muted; note.Format.SpaceBefore = 6;

        sec.AddParagraph("How to pay", StyleNames.Heading2);
        var pay = sec.AddParagraph();
        pay.AddFormattedText($"Pay {Money(q.SettlementAmount)} by {Date(q.ExpiresOn)}", TextFormat.Bold);
        pay.AddText(v.PayLink is null
            ? $" quoting reference {q.Reference}."
            : $" by card or instant EFT using the secure Pay Now link: {v.PayLink}");
        sec.AddParagraph("If the full amount is received by the pay-by date, the loan is closed, the remaining debit orders are " +
                         "stopped and a paid-up letter is issued. After that date a new statement is needed.");

        sec.AddParagraph("Acceptance", StyleNames.Heading2);
        if (q.AcceptedUtc is { } acc)
            sec.AddParagraph($"Accepted online by {q.AcceptedName} on {SastTime(acc)}, after confirming their ID number, from IP {q.AcceptedIp ?? "unknown"}.");
        else
            sec.AddParagraph("Not yet accepted. The client accepts online with their ID number and full name.");

        var r = new PdfDocumentRenderer { Document = doc };
        r.RenderDocument();
        using var ms = new MemoryStream();
        r.PdfDocument.Save(ms, false);
        return ms.ToArray();
    }

    private static bool IsImage(byte[]? b) =>
        b is { Length: > 4 } && ((b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) || (b[0] == 0xFF && b[1] == 0xD8));

    private static void Pairs(Section sec, IEnumerable<(string, string)> rows)
    {
        var t = sec.AddTable();
        t.Borders.Color = Rule; t.Borders.Width = 0.5;
        t.AddColumn(Unit.FromCentimeter(6)); t.AddColumn(Unit.FromCentimeter(11.4));
        foreach (var (k, val) in rows)
        {
            var row = t.AddRow(); row.TopPadding = 2; row.BottomPadding = 2;
            row.Cells[0].Shading.Color = Band;
            row.Cells[0].AddParagraph(k);
            row.Cells[1].AddParagraph(val);
        }
    }

    private static void Grid(Table t, double[] cm)
    {
        t.Borders.Color = Rule; t.Borders.Width = 0.5;
        foreach (var w in cm) t.AddColumn(Unit.FromCentimeter(w));
    }

    private static void Header(Table t, params string[] cells)
    {
        var row = t.AddRow(); row.Shading.Color = Band; row.HeadingFormat = true;
        for (var i = 0; i < cells.Length; i++)
        {
            var p = row.Cells[i].AddParagraph(cells[i]);
            p.Format.Font.Bold = true;
            if (i > 0 && cells.Length == 2) p.Format.Alignment = ParagraphAlignment.Right;
        }
    }

    private static void Row(Table t, bool bold, params string[] cells)
    {
        var row = t.AddRow(); row.TopPadding = 2; row.BottomPadding = 2;
        for (var i = 0; i < cells.Length; i++) row.Cells[i].AddParagraph(cells[i]).Format.Font.Bold = bold;
    }

    private static void Line(Table t, string label, decimal amount, bool bold = false)
    {
        var row = t.AddRow(); row.TopPadding = 2; row.BottomPadding = 2;
        if (bold) row.Shading.Color = Band;
        row.Cells[0].AddParagraph(label).Format.Font.Bold = bold;
        var p = row.Cells[1].AddParagraph(amount < 0 ? "-" + Money(-amount) : Money(amount));
        p.Format.Alignment = ParagraphAlignment.Right;
        p.Format.Font.Bold = bold;
    }
}
