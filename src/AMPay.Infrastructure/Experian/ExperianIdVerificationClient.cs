using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AMPay.Infrastructure.Experian;

/// <summary>
/// Experian Realtime ID Verification (spec v1.9, REST JSON): asks Home Affairs (HANIS / the
/// population register) about an SA ID number. One billable call per check. The photo is never
/// requested - it costs extra and may not be stored. ID numbers and credentials are never logged.
/// <para>
/// On Experian's UAT server the answer comes from an emulator ("Emulator Default"), so it is
/// marked simulated and the surname is not compared.
/// </para>
/// </summary>
public class ExperianIdVerificationClient : ILifeStatusVerifier
{
    public const string Method = "Home Affairs via Experian";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) });

    private readonly ExperianOptions _options;
    private readonly ILogger<ExperianIdVerificationClient> _log;
    private readonly HttpMessageHandler? _handler;

    public ExperianIdVerificationClient(IOptions<ExperianOptions> options, ILogger<ExperianIdVerificationClient> log,
        HttpMessageHandler? handler = null)
    {
        _options = options.Value;
        _log = log;
        _handler = handler;
    }

    private bool IsUat => _options.IdVerificationUrl.Contains("-uat", StringComparison.OrdinalIgnoreCase);

    public async Task<LifeStatusAnswer> VerifyAsync(string idNumber, string surname, CancellationToken ct = default)
    {
        if (!SaIdNumber.IsValid(idNumber))
            return Answer(VerificationResult.Inconclusive, null, "Not a valid SA ID number, so Home Affairs cannot be asked.");

        var request = new
        {
            auth = new { username = _options.Username, password = _options.Password },
            system_settings = new { version = "1.0", origin = _options.Origin },
            search_criteria = new
            {
                identity_number = idNumber,
                identity_type = "SID",
                want_photo = "N",
                want_allow_cache = _options.IdVerificationAllowCache ? "Y" : "N"
            }
        };

        IdvResponse? response;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
            var http = _handler is null ? Http : new HttpClient(_handler, disposeHandler: false);
            using var reply = await http.PostAsJsonAsync(_options.IdVerificationUrl, request, cts.Token);
            if (!reply.IsSuccessStatusCode)
            {
                _log.LogWarning("Experian ID verification answered HTTP {Status}.", (int)reply.StatusCode);
                return Answer(VerificationResult.Inconclusive, null, $"Experian could not be reached just now (HTTP {(int)reply.StatusCode}). Try again later.");
            }
            response = await reply.Content.ReadFromJsonAsync<IdvResponse>(cancellationToken: cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning("Experian ID verification failed: {Error}", ex.GetType().Name);
            return Answer(VerificationResult.Inconclusive, null, "Experian could not be reached just now. Try again later.");
        }

        var result = Interpret(response, surname, IsUat);
        _log.LogInformation("Experian ID verification {Reference}: {Result}.", result.Reference ?? "-", result.Result);
        return result;
    }

    /// <summary>Turns Experian's answer into a life-check result. Public for the tests.</summary>
    public static LifeStatusAnswer Interpret(IdvResponse? response, string surname, bool uat)
    {
        LifeStatusAnswer A(VerificationResult r, string? reference, string detail) =>
            new(r, Method, reference, (uat ? "Experian test service (emulator answer, not real Home Affairs data). " : "") + detail, uat);

        if (response is null)
            return A(VerificationResult.Inconclusive, null, "Experian sent an empty answer. Try again later.");

        if (!string.Equals(response.ResponseStatus, "Success", StringComparison.OrdinalIgnoreCase) || response.ErrorCode is not null)
            return A(VerificationResult.Inconclusive, null, $"Experian refused the check: {ServiceError(response.ErrorCode, response.ErrorDescription)}");

        var reference = response.ReturnData?.TransactionId;
        var block = response.ReturnData?.Block;
        if (block is null)
            return A(VerificationResult.Inconclusive, reference, "Experian returned no Home Affairs data. Try again later.");

        if (block.Error is { } code and not 0)
        {
            var (failed, text) = HomeAffairsError(code);
            return A(failed ? VerificationResult.Failed : VerificationResult.Inconclusive, reference, $"Home Affairs: {text} (code {code}).");
        }

        var cached = block.CacheResult == true || block.Cache == true
            ? $" Answer from Experian's stored copy{(block.VerifiedDate is { Length: > 0 } d ? $", last verified {d}" : "")}, as Home Affairs was offline."
            : "";

        if (block.Deceased == true)
            return A(VerificationResult.Failed, reference,
                $"Home Affairs records this ID number as deceased{(block.DateOfDeceased is { Length: > 0 } dd ? $" on {dd}" : "")}.{cached}");

        if (block.IdnBlocked == true)
            return A(VerificationResult.Failed, reference, $"Home Affairs has blocked this ID number on the population register.{cached}");

        if (!uat && !string.IsNullOrWhiteSpace(block.Surname) && !SameName(block.Surname, surname))
            return A(VerificationResult.Inconclusive, reference,
                $"The person is alive, but Home Affairs has the surname \"{block.Surname.Trim()}\", not \"{surname.Trim()}\". Check the client's ID document.{cached}");

        var who = string.Join(' ', new[] { block.Name, block.Surname }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
        return A(VerificationResult.Confirmed, reference,
            $"Alive on the population register{(who.Length > 0 ? $" as {who}" : "")}.{cached}");
    }

    private static bool SameName(string a, string b)
    {
        static string N(string s) => new(s.Where(char.IsLetter).Select(char.ToUpperInvariant).ToArray());
        return N(a) == N(b);
    }

    /// <summary>Errors Home Affairs returns inside a successful answer. True = the ID itself is the problem.</summary>
    private static (bool Failed, string Text) HomeAffairsError(int code) => code switch
    {
        2 => (false, "unavailable on HANIS"),
        7002 => (false, "Home Affairs is unavailable"),
        10008 => (false, "internal error at Home Affairs"),
        10088 => (false, "the population register is not available"),
        5001 or 5002 or 5003 => (false, "no stored copy of this ID number"),
        10004 => (true, "invalid ID number, not on HANIS"),
        10070 => (true, "ID number not registered on HANIS"),
        7001 => (true, "the ID number is invalid"),
        7003 => (true, "the ID number was not found on HANIS"),
        500 => (true, "not currently a valid ID number on the population register"),
        600 => (true, "the ID number is marked for deletion on the population register"),
        800 => (true, "the ID number is valid but not found on the population register"),
        _ => (false, "unexpected error")
    };

    private static string ServiceError(string? code, string? description) => code switch
    {
        "IMS_606" => "the Experian username or password is wrong.",
        "IMS_608" => "this Experian account is not switched on for ID verification. Ask Experian to enable it.",
        "IDV_201" => "invalid SA ID number.",
        _ when code?.StartsWith("IDV_8", StringComparison.Ordinal) == true || code?.StartsWith("IDV_9", StringComparison.Ordinal) == true
            => "Home Affairs could not be reached through Experian. Try again later.",
        _ => $"{description ?? "unknown error"}{(code is null ? "" : $" ({code})")}"
    };

    private LifeStatusAnswer Answer(VerificationResult r, string? reference, string detail) =>
        new(r, Method, reference, detail, IsUat);
}

public class IdvResponse
{
    [JsonPropertyName("response_status")] public string? ResponseStatus { get; set; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; set; }
    [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
    [JsonPropertyName("return_data")] public IdvReturnData? ReturnData { get; set; }
}

public class IdvReturnData
{
    [JsonPropertyName("transaction_id")] public string? TransactionId { get; set; }
    [JsonPropertyName("id_verification_data_block")] public IdvBlock? Block { get; set; }
}

public class IdvBlock
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("surname")] public string? Surname { get; set; }
    [JsonPropertyName("deceased")] public bool? Deceased { get; set; }
    [JsonPropertyName("date_of_deceased")] public string? DateOfDeceased { get; set; }
    [JsonPropertyName("idn_blocked")] public bool? IdnBlocked { get; set; }
    [JsonPropertyName("error")] public int? Error { get; set; }
    [JsonPropertyName("cache")] public bool? Cache { get; set; }
    [JsonPropertyName("cache_result")] public bool? CacheResult { get; set; }
    [JsonPropertyName("verified_date")] public string? VerifiedDate { get; set; }
}
