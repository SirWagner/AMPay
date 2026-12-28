using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AMPay.Domain.Netcash;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AMPay.Infrastructure.Experian;

/// <summary>Experian South Africa, called directly (not through Netcash). Credentials never go in the repo.</summary>
public class ExperianOptions
{
    public const string Section = "Experian";

    /// <summary>Off by default: Experian enquiries then go through Netcash risk reports (or the stub).</summary>
    public bool Live { get; set; }

    /// <summary>Normal Search V2 REST. UAT until Experian signs the subscriber off for production.</summary>
    public string NormalSearchUrl { get; set; } = "https://apis-uat.experian.co.za:9443/nsv2/NormalSearchService";

    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>pOrigin / myOrigin: the originating application, at most 5 characters.</summary>
    public string Origin { get; set; } = "AMPAY";

    /// <summary>CPA and NLR accounts; the branch must be switched on for them (error -137 otherwise).</summary>
    public bool CpaPlusNlr { get; set; } = true;

    /// <summary>Compuscore (480-710); needs CS and CPA/NLR data and a branch switched on for it (-140).</summary>
    public bool CompuScore { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 90;

    public bool IsConfigured => Live && Username.Length > 0 && Password.Length > 0;

    /// <summary>Home Affairs ID verification through Experian: its own switch, as every call is billed.</summary>
    public bool IdVerificationLive { get; set; }

    /// <summary>Realtime ID Verification REST. UAT answers from an emulator.</summary>
    public string IdVerificationUrl { get; set; } = "https://apis-uat.experian.co.za:9443/IDVService/RequestIDVInfo";

    /// <summary>When Home Affairs is offline, answer from Experian's stored copy. Off: the check then waits for Home Affairs.</summary>
    public bool IdVerificationAllowCache { get; set; }

    public bool IsIdVerificationConfigured => IdVerificationLive && Username.Length > 0 && Password.Length > 0;
}

/// <summary>
/// Experian Normal Search V2 (spec v2.20, REST JSON): one billable call returns the consumer credit
/// report. The result (<c>JPDF2</c>) is a base64 PK-zip holding the PDF report and a JSON copy; the
/// PDF is the record, and the Compuscore is read from the JSON when it is there. Experian answers in
/// the call, so <see cref="SubmitAsync"/> does the enquiry and <see cref="FetchReportAsync"/> hands
/// the PDF over from memory. ID numbers and credentials are never logged.
/// </summary>
public class ExperianNormalSearchClient : ICreditBureauClient
{
    public const string TokenPrefix = "EXP-";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) });

    private readonly ExperianOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ExperianNormalSearchClient> _log;

    public ExperianNormalSearchClient(IOptions<ExperianOptions> options, IMemoryCache cache, ILogger<ExperianNormalSearchClient> log)
    {
        _options = options.Value;
        _cache = cache;
        _log = log;
    }

    public async Task<NetcashResult<string>> SubmitAsync(CreditCheckRequest request, CancellationToken ct = default)
    {
        if (!_options.IsConfigured)
            return NetcashResult<string>.Fail(NetcashCodes.NoActiveServiceKey, "Experian is not set up: its username and password are not loaded.");
        if (request.Subject is null)
            return NetcashResult<string>.Fail(NetcashCodes.ParameterError, "Experian needs the client's gender, date of birth and address.");
        if (Problem(request) is { } problem)
            return NetcashResult<string>.Fail(NetcashCodes.ParameterError, problem);

        var body = BuildRequest(request, _options).ToJsonString();
        string text;
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, _options.NormalSearchUrl) { Content = new StringContent(body, Encoding.UTF8) };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
            using var response = await Http.SendAsync(message, cts.Token);
            text = await response.Content.ReadAsStringAsync(cts.Token);
            if (!response.IsSuccessStatusCode && !text.TrimStart().StartsWith('{'))
                return NetcashResult<string>.Fail(NetcashCodes.GeneralServiceError, $"Experian answered with HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning("Experian Normal Search unreachable: {Message}", ex.Message);
            return NetcashResult<string>.Fail(NetcashCodes.GeneralServiceError, "Could not reach Experian. Nothing was recorded; try again shortly.");
        }

        var reply = ParseReply(text);
        _log.LogInformation("Experian Normal Search for {Reference}: {Outcome}.", request.AccountReference,
            reply.Report is null ? $"error {reply.ErrorCode} {reply.Error}" : $"report {reply.Report.Pdf?.Length ?? 0} bytes, score {reply.Report.Score?.ToString() ?? "-"}");
        if (reply.Report is null)
            return NetcashResult<string>.Fail(reply.ErrorCode ?? NetcashCodes.GeneralServiceError, ErrorText(reply.ErrorCode, reply.Error));

        var token = TokenPrefix + Guid.NewGuid().ToString("N")[..20];
        _cache.Set(token, reply.Report, TimeSpan.FromHours(1));
        return NetcashResult<string>.Ok(token);
    }

    public Task<NetcashResult<byte[]>> FetchReportAsync(string fileToken, CancellationToken ct = default) =>
        Task.FromResult(_cache.TryGetValue(fileToken, out ExperianReport? r) && r!.Pdf is { Length: > 0 } pdf
            ? NetcashResult<byte[]>.Ok(pdf)
            : NetcashResult<byte[]>.Fail(NetcashCodes.GeneralServiceError,
                "Experian's report was not kept (the app restarted before it was filed). Run the check again."));

    public int? ScoreFor(string fileToken) => _cache.TryGetValue(fileToken, out ExperianReport? r) ? r!.Score : null;

    // ---------------------------------------------------------------- request

    /// <summary>What Experian refuses (spec section 8), caught before a billable call.</summary>
    public static string? Problem(CreditCheckRequest r)
    {
        var s = r.Subject!;
        if (s.Gender is not ('M' or 'F')) return "Experian needs the client's gender (male or female).";
        if (s.DateOfBirth is null) return "Experian needs the client's date of birth.";
        if (string.IsNullOrWhiteSpace(s.Address1) || string.IsNullOrWhiteSpace(s.Address2))
            return "Experian needs the client's physical address (street and suburb or town).";
        if (Digits(s.PostalCode) is not { Length: >= 4 and <= 5 }) return "Experian needs the client's postal code.";
        return null;
    }

    public static JsonObject BuildRequest(CreditCheckRequest r, ExperianOptions o)
    {
        var s = r.Subject!;
        var cell = Digits(s.Cell);
        if (cell.StartsWith("27") && cell.Length == 11) cell = cell[2..];
        if (cell.StartsWith('0')) cell = cell[1..];

        var names = (s.MiddleNames ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new JsonObject
        {
            ["username"] = o.Username,
            ["password"] = o.Password,
            ["myOrigin"] = Cut(o.Origin, 5),
            ["dllVersion"] = "1.0",
            ["searchCriteria"] = new JsonObject
            {
                ["publicDomainSearch"] = "Y",
                ["csData"] = "Y",
                ["cpaPlusNLRData"] = o.CpaPlusNlr ? "Y" : "N",
                ["deeds"] = "N",
                ["directors"] = "N",
                ["runCompuScore"] = o.CompuScore && o.CpaPlusNlr ? "Y" : "N",
                ["runCodix"] = "N",
                ["passportFlag"] = "N",
                ["identity_number"] = r.IdNumber,
                ["forename"] = Cut(Name(r.FirstName), 35),
                ["forename2"] = Cut(Name(names.ElementAtOrDefault(0)), 35),
                ["forename3"] = Cut(Name(names.ElementAtOrDefault(1)), 35),
                ["surname"] = Cut(Name(r.Surname), 35),
                ["gender"] = s.Gender.ToString(),
                ["dateOfBirth"] = s.DateOfBirth!.Value.ToString("yyyyMMdd"),
                ["address1"] = Cut(s.Address1!, 40),
                ["address2"] = Cut(s.Address2!, 25),
                ["address3"] = Cut(s.Address3 ?? "", 25),
                ["address4"] = Cut(s.Address4 ?? "", 25),
                ["postalCode"] = Digits(s.PostalCode),
                ["homeTelCode"] = "",
                ["homeTelNo"] = "",
                ["workTelCode"] = "",
                ["workTelNo"] = "",
                ["cellTelNo"] = Cut(cell, 13),
                ["clientConsent"] = "Y",
                ["adrs_Mandatory"] = "Y",
                ["resultType"] = "JPDF2",
                ["enqPurpose"] = EnquiryPurpose(r.ReasonCode).ToString()
            }
        };
    }

    /// <summary>
    /// Experian's purposes (spec 7.3) for our NCA s81 reasons: 12 credit assessment for an
    /// application, 11 affordability, 16 account management for an existing borrower.
    /// </summary>
    public static int EnquiryPurpose(int reasonCode) => reasonCode switch
    {
        CreditCheckReasons.CreditLimitManagement => 16,
        CreditCheckReasons.FinancialMeansAssessment => 11,
        _ => 12
    };

    // ---------------------------------------------------------------- reply

    public record ExperianReport(byte[]? Pdf, int? Score);
    public record Reply(ExperianReport? Report, string? ErrorCode, string? Error);

    /// <summary>
    /// TransReplyClass: transactionCompleted, errorCode, errorString, retData. Names are matched
    /// without regard to case or a leading "p", since the REST shape is not in the spec.
    /// </summary>
    public static Reply ParseReply(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return new Reply(null, null, "Experian's answer could not be read."); }

        var fields = Flatten(root).GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.First().Value);
        string? Get(params string[] names) => names.Select(n => fields.GetValueOrDefault(n)).FirstOrDefault(v => v is not null);

        var completed = Get("transactioncompleted", "ptransactioncompleted") is { } c && c.Equals("true", StringComparison.OrdinalIgnoreCase);
        var code = Get("errorcode", "perrorcode");
        var error = Get("errorstring", "perrorstring");
        // The live service prefixes its fields with p (pTransactionCompleted, pRetData), unlike the spec.
        var data = Get("retdata", "pretdata");

        if (!completed || string.IsNullOrWhiteSpace(data))
            return new Reply(null, string.IsNullOrWhiteSpace(code) ? null : code.Trim(), error ?? "Experian did not complete the enquiry.");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(data.Trim()); }
        catch (FormatException) { return new Reply(null, code, "Experian's report could not be decoded."); }

        // Fewer than 5 bytes is an error code, not a file (spec 9.1).
        if (bytes.Length < 5) return new Reply(null, Encoding.ASCII.GetString(bytes).Trim(), null);

        if (bytes[0] == 'P' && bytes[1] == 'K')
        {
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            byte[]? pdf = null;
            int? score = null;
            foreach (var entry in zip.Entries)
            {
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var content = ms.ToArray();
                if (entry.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) pdf ??= content;
                else score ??= FindScore(Encoding.UTF8.GetString(content));
            }
            return new Reply(new ExperianReport(pdf, score), null, null);
        }

        // A bare PDF (PDF2 result type).
        return bytes.Length > 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "%PDF"
            ? new Reply(new ExperianReport(bytes, null), null, null)
            : new Reply(null, code, "Experian's report was in an unexpected format.");
    }

    /// <summary>
    /// The Compuscore from the JSON or XML copy of the report: the first whole number between 0
    /// and 999 under a name containing "compuscore" or, failing that, "score".
    /// </summary>
    public static int? FindScore(string text)
    {
        // Experian's JSON copy: EnqCC_CompuSCORE is a list of scores by type; the first real one (SU,
        // the Compuscore) is the score. COMPUSCORE elsewhere is only a Y/1 flag that one was run.
        var block = Regex.Match(text, @"""EnqCC_CompuSCORE""\s*:\s*\[(.*?)\]", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (block.Success)
        {
            foreach (Match m in Regex.Matches(block.Groups[1].Value, @"""SCORE""\s*:\s*""?(\d{1,4})""?", RegexOptions.IgnoreCase))
                if (int.Parse(m.Groups[1].Value) is > 0 and var v) return v;
            return null;
        }

        foreach (var pattern in new[] { "compuscore", "score" })
        {
            var json = Regex.Match(text, $"\"[A-Za-z_]*{pattern}[A-Za-z_]*\"\\s*:\\s*\"?(\\d{{1,3}})\"?", RegexOptions.IgnoreCase);
            if (json.Success) return int.Parse(json.Groups[1].Value);
            var xml = Regex.Match(text, $"<([A-Za-z_]*{pattern}[A-Za-z_]*)>\\s*(\\d{{1,3}})\\s*</\\1>", RegexOptions.IgnoreCase);
            if (xml.Success) return int.Parse(xml.Groups[2].Value);
        }
        return null;
    }

    /// <summary>What an Experian error means for the person at the screen.</summary>
    public static string ErrorText(string? code, string? error)
    {
        var n = code?.Trim().TrimStart('-');
        var plain = n switch
        {
            "103" => "Experian refused the username or password.",
            "104" => "Experian has not switched this branch on for Normal Search.",
            "109" => "Experian needs the client's consent recorded.",
            "137" => "Experian has not switched this branch on for CPA and NLR accounts.",
            "140" => "Experian has not switched this branch on for Compuscore.",
            "144" or "146" => "The Experian branch has run out of enquiry credits.",
            "178" => "Experian says the date in the ID number is not valid.",
            _ => null
        };
        return $"Experian did not return a report ({(code is null ? "no code" : "code " + code.Trim())}): {plain ?? error ?? "unknown error"}";
    }

    private static IEnumerable<KeyValuePair<string, string?>> Flatten(JsonNode? node)
    {
        if (node is JsonObject o)
            foreach (var (k, v) in o)
            {
                if (v is JsonValue jv) yield return new(Key(k), jv.ToString());
                else foreach (var inner in Flatten(v)) yield return inner;
            }
        else if (node is JsonArray a)
            foreach (var v in a) foreach (var inner in Flatten(v)) yield return inner;
    }

    private static string Key(string k)
    {
        var lower = k.Trim().ToLowerInvariant();
        return lower == "ptransactioncompleted" ? lower[1..] : lower;
    }

    private static string Digits(string? s) => new((s ?? "").Where(char.IsAsciiDigit).ToArray());
    private static string Name(string? s) => Regex.Replace((s ?? "").Trim(), @"[^A-Za-z \-']", "");
    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>
/// Sends Experian enquiries straight to Experian when it is set up, and everything else (and
/// Experian when it is not) the way it went before: Netcash risk reports or the stub.
/// </summary>
public class RoutingCreditBureauClient : ICreditBureauClient
{
    private readonly ICreditBureauClient _inner;
    private readonly ExperianNormalSearchClient? _experian;

    public RoutingCreditBureauClient(ICreditBureauClient inner, ExperianNormalSearchClient? experian)
    {
        _inner = inner;
        _experian = experian;
    }

    public Task<NetcashResult<string>> SubmitAsync(CreditCheckRequest request, CancellationToken ct = default) =>
        _experian is not null && request.Bureau == CreditBureau.Experian
            ? _experian.SubmitAsync(request, ct)
            : _inner.SubmitAsync(request, ct);

    public Task<NetcashResult<byte[]>> FetchReportAsync(string fileToken, CancellationToken ct = default) =>
        _experian is not null && fileToken.StartsWith(ExperianNormalSearchClient.TokenPrefix, StringComparison.Ordinal)
            ? _experian.FetchReportAsync(fileToken, ct)
            : _inner.FetchReportAsync(fileToken, ct);

    public int? ScoreFor(string fileToken) =>
        _experian is not null && fileToken.StartsWith(ExperianNormalSearchClient.TokenPrefix, StringComparison.Ordinal)
            ? _experian.ScoreFor(fileToken)
            : _inner.ScoreFor(fileToken);
}
