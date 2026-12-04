using KopCashDesk.Core;
using KopCashDesk.Data;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KopCashDesk.Desktop;

public sealed record FirstOfdConnectionSettings(string BaseUrl, string OrganizationKey)
{
    public static FirstOfdConnectionSettings FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        static string Read(JsonElement element, string name, string alias) =>
            (element.TryGetProperty(name, out var value) || element.TryGetProperty(alias, out value)) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        return new(Read(root, nameof(BaseUrl), "baseUrl"), Read(root, nameof(OrganizationKey), "organizationKey"));
    }

    public static bool TryNormalizeBaseUrl(string value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var candidate)) return false;
        if (candidate.Scheme != Uri.UriSchemeHttps || candidate.Port != 443 || !string.IsNullOrEmpty(candidate.UserInfo) ||
            !string.IsNullOrEmpty(candidate.Query) || !string.IsNullOrEmpty(candidate.Fragment)) return false;
        if (candidate.AbsolutePath.Trim('/') is not "") return false;
        if (!candidate.IdnHost.Equals("universal-api.1-ofd.ru", StringComparison.OrdinalIgnoreCase)) return false;
        uri = new UriBuilder(candidate) { Path = "/", Query = "", Fragment = "" }.Uri;
        return true;
    }
}

public sealed record FirstOfdCredentials(string ApiKey);

public sealed record FirstOfdRegister(
    string RegistrationNumber,
    string FiscalDriveNumber,
    string RegisterSerial,
    string DisplayName,
    string PointName,
    IReadOnlyList<string> FiscalDriveNumbers);

public sealed record FirstOfdImportSummary(
    int RegistersRead,
    int DocumentsRead,
    int OperationsInserted,
    int OperationsUpdated,
    int DuplicateOperationsSkipped,
    int UnmappedDocuments,
    int UnsupportedDocuments)
{
    public string ToDisplayText() =>
        $"ККТ получено: {RegistersRead}\n" +
        $"Документов ОФД прочитано: {DocumentsRead}\n" +
        $"Операций добавлено: {OperationsInserted}\n" +
        $"Операций обновлено при повторной загрузке: {OperationsUpdated}\n" +
        $"Компонентов чеков, уже найденных в другом фискальном источнике: {DuplicateOperationsSkipped}\n" +
        $"Документов без определённой точки: {UnmappedDocuments}\n" +
        $"Неподдерживаемых документов пропущено: {UnsupportedDocuments}";
}

/// <summary>Client for the First OFD reconciliation API. It stores no credentials and never logs responses.</summary>
public sealed class FirstOfdApiClient
{
    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly string _apiKey;
    private string? _bearerToken;

    public FirstOfdApiClient(HttpClient http, string baseUrl, string apiKey)
    {
        if (!FirstOfdConnectionSettings.TryNormalizeBaseUrl(baseUrl, out var baseUri) || baseUri is null)
            throw new ArgumentException("Укажите HTTPS-адрес API Первого ОФД.", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("Не задан API-ключ Первого ОФД.", nameof(apiKey));
        _http = http;
        _baseUri = baseUri;
        _apiKey = apiKey;
    }

    public async Task CheckAsync(string organizationKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(organizationKey)) throw new ArgumentException("Не задан ИНН организации для API.", nameof(organizationKey));
        await EnsureAuthorizedAsync(cancellationToken).ConfigureAwait(false);
        using var response = await SendAuthorizedAsync(HttpMethod.Get,
            $"api/rent/v2/organisations/{Uri.EscapeDataString(organizationKey.Trim())}/kkms", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FirstOfdRegister>> GetRegistersAsync(string organizationKey, CancellationToken cancellationToken = default)
    {
        await EnsureAuthorizedAsync(cancellationToken).ConfigureAwait(false);
        using var response = await SendAuthorizedAsync(HttpMethod.Get,
            $"api/rent/v2/organisations/{Uri.EscapeDataString(organizationKey.Trim())}/kkms", cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent) return Array.Empty<FirstOfdRegister>();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (!root.TryGetProperty("kkms", out var kkms) || kkms.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Первый ОФД вернул ответ без списка касс.");

        var result = new List<FirstOfdRegister>();
        foreach (var item in kkms.EnumerateArray())
        {
            var reg = ReadString(item, "kkmRegId");
            if (string.IsNullOrWhiteSpace(reg)) continue;
            var fiscalNumbers = new HashSet<string>(StringComparer.Ordinal);
            var currentFn = ReadString(item, "fsFactoryNumber");
            if (!string.IsNullOrWhiteSpace(currentFn)) fiscalNumbers.Add(currentFn);
            if (item.TryGetProperty("fiscalDrives", out var drives) && drives.ValueKind == JsonValueKind.Array)
                foreach (var drive in drives.EnumerateArray())
                {
                    var fn = ReadString(drive, "fsFactoryNumber");
                    if (!string.IsNullOrWhiteSpace(fn)) fiscalNumbers.Add(fn);
                }

            result.Add(new FirstOfdRegister(
                reg,
                currentFn,
                ReadString(item, "kkmFactoryNumber"),
                FirstNonEmpty(ReadString(item, "kkmInternalName"), ReadString(item, "title"), reg),
                FirstNonEmpty(ReadString(item, "title"), ReadString(item, "address")),
                fiscalNumbers.ToArray()));
        }
        return result;
    }

    public async Task<IReadOnlyList<JsonElement>> GetDocumentsAsync(
        string organizationKey,
        string registrationNumber,
        string fiscalDriveNumber,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default)
    {
        if (to < from) throw new ArgumentOutOfRangeException(nameof(to), "Конец периода раньше начала.");
        var all = new List<JsonElement>();
        for (var start = from; start <= to;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = start.AddDays(29) < to ? start.AddDays(29) : to;
            var query = new Dictionary<string, string>
            {
                ["kkmRegId"] = registrationNumber,
                ["fsFactoryNumber"] = fiscalDriveNumber,
                ["fromDate"] = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00.000",
                ["toDate"] = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T23:59:59.999"
            };
            var path = $"api/rent/v2/organisations/{Uri.EscapeDataString(organizationKey.Trim())}/documents?" +
                       string.Join("&", query.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
            using var response = await SendAuthorizedAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                start = end.AddDays(1);
                continue;
            }
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!body.RootElement.TryGetProperty("documents", out var documents) || documents.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Первый ОФД вернул ответ без массива документов.");
            all.AddRange(documents.EnumerateArray().Select(x => x.Clone()));
            start = end.AddDays(1);
        }
        return all;
    }

    private async Task EnsureAuthorizedAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_bearerToken)) return;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "api/auth"))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { apiKey = _apiKey }), Encoding.UTF8, "application/json")
        };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        var token = ReadString(body.RootElement, "token");
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidDataException("Первый ОФД не вернул токен авторизации.");
        _bearerToken = token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? token : "Bearer " + token;
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(HttpMethod method, string relativePath, CancellationToken cancellationToken)
    {
        await EnsureAuthorizedAsync(cancellationToken).ConfigureAwait(false);
        var response = await SendWithTokenAsync(method, relativePath, _bearerToken!, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized && response.StatusCode != HttpStatusCode.Forbidden) return response;
        response.Dispose();
        _bearerToken = null;
        await EnsureAuthorizedAsync(cancellationToken).ConfigureAwait(false);
        return await SendWithTokenAsync(method, relativePath, _bearerToken!, cancellationToken).ConfigureAwait(false);
    }

    private Task<HttpResponseMessage> SendWithTokenAsync(HttpMethod method, string relativePath, string token, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUri, relativePath));
        request.Headers.TryAddWithoutValidation("Authorization", token);
        request.Headers.Accept.ParseAdd("application/json");
        return SendAndDisposeRequestAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAndDisposeRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try { return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false); }
        finally { request.Dispose(); }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        _ = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        throw new HttpRequestException($"Первый ОФД вернул HTTP {(int)response.StatusCode} ({response.StatusCode}).", null, response.StatusCode);
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
}

public sealed class FirstOfdApiImporter
{
    public const string Source = "FirstOfd.API";
    private readonly KopCashDesk.Data.Database _database;

    public FirstOfdApiImporter(KopCashDesk.Data.Database database) => _database = database;

    public async Task<FirstOfdImportSummary> ImportAsync(
        FirstOfdApiClient api,
        KopCashDesk.Core.Organization organization,
        string organizationKey,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default)
    {
        var registers = await api.GetRegistersAsync(organizationKey, cancellationToken).ConfigureAwait(false);
        var docsRead = 0;
        var inserted = 0;
        var updated = 0;
        var duplicateSkipped = 0;
        var unmapped = 0;
        var unsupported = 0;
        var bindingCache = new Dictionary<(string Reg, string Fn, DateOnly Day), KopCashDesk.Core.RegisterBinding>();

        foreach (var register in registers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<string> fiscalNumbers = register.FiscalDriveNumbers.Count > 0
                ? register.FiscalDriveNumbers
                : new[] { register.FiscalDriveNumber };
            foreach (var fn in fiscalNumbers.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
            {
                var documents = await api.GetDocumentsAsync(organizationKey, register.RegistrationNumber, fn, from, to, cancellationToken).ConfigureAwait(false);
                foreach (var document in documents)
                {
                    docsRead++;
                    var dateText = ReadString(document, "transactionDate");
                    if (!DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var occurredAt))
                    {
                        unsupported++;
                        continue;
                    }
                    var ticket = document.TryGetProperty("ticket", out var ticketElement) && ticketElement.ValueKind == JsonValueKind.Object ? ticketElement : default;
                    if (ticket.ValueKind == JsonValueKind.Undefined)
                    {
                        unsupported++;
                        continue;
                    }

                    var transactionType = ReadString(document, "transactionType");
                    var operationType = ReadInt(ticket, "operationType");
                    var isCloseShift = transactionType.Contains("закрытии смены", StringComparison.OrdinalIgnoreCase) ||
                                       transactionType.Contains("закрытие смены", StringComparison.OrdinalIgnoreCase) ||
                                       transactionType.Contains("CLOSE_SHIFT", StringComparison.OrdinalIgnoreCase);
                    // Shift reports continue to come from the existing Taxcom/Frontol reports.
                    // Do not store a second shift total from OFD for the same business day.
                    if (isCloseShift) { unsupported++; continue; }
                    var isCorrection = transactionType.Contains("коррекц", StringComparison.OrdinalIgnoreCase) ||
                                       transactionType.Contains("CORRECTION", StringComparison.OrdinalIgnoreCase);
                    if (operationType is not 1 and not 2)
                    {
                        unsupported++;
                        continue;
                    }

                    var fd = ReadString(document, "fiscalDocumentNumber");
                    var fiscalSign = ReadString(document, "fiscalSign");
                    if (string.IsNullOrWhiteSpace(fd) && string.IsNullOrWhiteSpace(fiscalSign))
                    {
                        unsupported++;
                        continue;
                    }
                    var shiftNumber = ReadNullableInt(document, "shiftNum");
                    var stableId = BuildExternalId(organization.TaxId, register.RegistrationNumber, fn, fd, fiscalSign, transactionType, occurredAt);
                    var sourceDocumentId = _database.RegisterSourceDocument(Source, stableId,
                        HashText(document.GetRawText()), $"Первый ОФД {register.RegistrationNumber} ФД {fd}");
                    var day = DateOnly.FromDateTime(occurredAt.LocalDateTime);
                    if (!bindingCache.TryGetValue((register.RegistrationNumber, fn, day), out var binding))
                    {
                        binding = KopCashDesk.Data.RegisterBindingService.Resolve(
                            _database, organization.Id, register.RegisterSerial, fn, register.RegistrationNumber,
                            register.DisplayName, register.PointName, day);
                        bindingCache[(register.RegistrationNumber, fn, day)] = binding;
                    }

                    if (binding.LocationId is null) unmapped++;
                    var kind = isCorrection ? KopCashDesk.Core.OperationKind.Correction :
                        operationType == 2 ? KopCashDesk.Core.OperationKind.Return : KopCashDesk.Core.OperationKind.Sale;
                    var sign = operationType == 2 ? -1m : 1m;

                    var parts = new[]
                    {
                        ("cash", KopCashDesk.Core.PaymentKind.Cash, ReadDecimal(ticket, "cashTotalSum")),
                        ("electronic", KopCashDesk.Core.PaymentKind.Electronic, ReadDecimal(ticket, "ecashTotalSum")),
                        ("other", KopCashDesk.Core.PaymentKind.Other,
                            ReadDecimal(ticket, "prepaymentSum") + ReadDecimal(ticket, "postpaymentSum") + ReadDecimal(ticket, "counterSubmissionSum"))
                    };
                    var importedAny = false;
                    foreach (var part in parts)
                    {
                        var amount = KopCashDesk.Core.Money.Normalize(part.Item3 * sign);
                        if (amount == 0m) continue;
                        importedAny = true;
                        var operation = new KopCashDesk.Core.CashOperation(
                            Source, stableId + ":" + part.Item1, organization.Id, binding.LocationId, occurredAt,
                            KopCashDesk.Core.SourceKind.Fiscal, kind, part.Item2, amount, sourceDocumentId,
                            fn, register.RegisterSerial, register.RegistrationNumber, register.DisplayName, shiftNumber);
                        if (_database.HasEquivalentFiscalOperation(operation))
                        {
                            duplicateSkipped++;
                            continue;
                        }
                        var added = _database.UpsertFiscalOperation(operation);
                        if (added) inserted++; else updated++;
                    }
                    if (!importedAny) unsupported++;
                }
            }
        }

        _database.RebuildCrossSourceShiftMatches();
        _database.Audit("firstofd.api.import",
            $"org={organization.TaxId}; from={from:yyyy-MM-dd}; to={to:yyyy-MM-dd}; registers={registers.Count}; documents={docsRead}; inserted={inserted}; updated={updated}; duplicates={duplicateSkipped}; unmapped={unmapped}; skipped={unsupported}");
        return new(registers.Count, docsRead, inserted, updated, duplicateSkipped, unmapped, unsupported);
    }

    public static string BuildExternalId(string organizationTaxId, string registrationNumber, string fiscalDriveNumber,
        string documentNumber, string fiscalSign, string transactionType, DateTimeOffset occurredAt)
    {
        var identity = string.Join("|", organizationTaxId.Trim(), Digits(registrationNumber), Digits(fiscalDriveNumber),
            Digits(documentNumber), Digits(fiscalSign), transactionType.Trim().ToUpperInvariant(), occurredAt.ToString("O", CultureInfo.InvariantCulture));
        return HashText(identity);
    }

    private static string Digits(string value) => new(value.Where(char.IsDigit).ToArray());
    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined ? value.ToString() : "";
    private static int ReadInt(JsonElement element, string name) => ReadNullableInt(element, name) ?? 0;
    private static int? ReadNullableInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;
    private static decimal ReadDecimal(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return 0m;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out number) ? number : 0m;
    }
}
