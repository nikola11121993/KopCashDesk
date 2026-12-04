using KopCashDesk.Core;
using KopCashDesk.Data;
using KopCashDesk.Desktop;
using Microsoft.Data.Sqlite;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Xunit;

namespace KopCashDesk.Tests;

public sealed class FirstOfdApiTests
{
    [Fact]
    public void ConnectionSettings_ReadProfilesSavedByTheUiAndLegacyCamelCase()
    {
        var settings = new FirstOfdConnectionSettings("https://universal-api.1-ofd.ru", "1234567890");
        Assert.Equal(settings, FirstOfdConnectionSettings.FromJson(JsonSerializer.Serialize(settings)));
        Assert.Equal(settings, FirstOfdConnectionSettings.FromJson(JsonSerializer.Serialize(settings,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })));
    }

    [Fact]
    public void Initialize_ReplacesOldViewAndKeepsOnlyTheOverlappingShiftInTotals()
    {
        var folder = NewFolder();
        try
        {
            var database = new Database(Path.Combine(folder, "cashdesk.db"));
            database.Initialize();
            var organization = new Organization(Guid.NewGuid(), "Организация", "1234567890");
            var point = new Location(Guid.NewGuid(), organization.Id, "Точка", "Асбест");
            database.Save(organization);
            database.Save(point);
            const string fn = "9287440300123456";
            var date = new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);
            database.Save(new ShiftClosure("Taxcom.ShiftReport", "shift-1", organization.Id, point.Id,
                date, 100m, 0m, 100m, fn, 12));
            database.UpsertFiscalOperation(new CashOperation("Taxcom.ShiftReport", "shift-1:electronic", organization.Id, point.Id,
                date, SourceKind.Fiscal, OperationKind.Sale, PaymentKind.Electronic, 100m, null, fn, "", "", "", 12));
            database.UpsertFiscalOperation(new CashOperation(FirstOfdApiImporter.Source, "covered", organization.Id, point.Id,
                date, SourceKind.Fiscal, OperationKind.Sale, PaymentKind.Electronic, 100m, null, fn, "", "", "", 12));
            database.UpsertFiscalOperation(new CashOperation(FirstOfdApiImporter.Source, "uncovered", organization.Id, point.Id,
                date, SourceKind.Fiscal, OperationKind.Sale, PaymentKind.Electronic, 20m, null, fn, "", "", "", 13));
            using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path }.ToString()))
            {
                sqlite.Open();
                using var legacy = sqlite.CreateCommand();
                legacy.CommandText = """
                    DROP VIEW canonical_fiscal_operations;
                    CREATE VIEW canonical_fiscal_operations AS SELECT * FROM operations WHERE source_kind='Fiscal';
                    """;
                legacy.ExecuteNonQuery();
            }

            Assert.Equal(220m, Assert.Single(database.CanonicalPointDaySummaries(organization.Id, 2026, 9, point.Id)).FiscalElectronic);
            database.Initialize();
            database.Initialize();
            Assert.Equal(120m, Assert.Single(database.CanonicalPointDaySummaries(organization.Id, 2026, 9, point.Id)).FiscalElectronic);
            Assert.Contains(database.Operations(organization.Id), x => x.Source == FirstOfdApiImporter.Source && x.Amount == 100m);
        }
        finally { TryDelete(folder); }
    }

    [Theory]
    [InlineData("https://universal-api.1-ofd.ru", true)]
    [InlineData("http://universal-api.1-ofd.ru", false)]
    [InlineData("https://example.com", false)]
    [InlineData("https://api.1-ofd.ru", false)]
    [InlineData("https://universal-api.1-ofd.ru:4443", false)]
    [InlineData("https://user@universal-api.1-ofd.ru", false)]
    [InlineData("https://universal-api.1-ofd.ru/path", false)]
    public void ApiBaseUrl_RequiresSecureFirstOfdHost(string input, bool expected)
    {
        Assert.Equal(expected, FirstOfdConnectionSettings.TryNormalizeBaseUrl(input, out _));
    }

    [Fact]
    public async Task Documents_AreRequestedInAtMostThirtyDayWindows_AndUseBearerToken()
    {
        var requests = new List<(string Method, string Url, string? Authorization)>();
        var handler = new StubHandler((request, _) =>
        {
            requests.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.TryGetValues("Authorization", out var auth) ? auth.Single() : null));
            if (request.RequestUri.AbsolutePath == "/api/auth")
                return Json("{\"token\":\"Bearer unit-test-token\"}");
            return Json("{\"documents\":[]}");
        });
        using var http = new HttpClient(handler);
        var api = new FirstOfdApiClient(http, "https://universal-api.1-ofd.ru", "test-api-key");

        var documents = await api.GetDocumentsAsync("6683009222", "000123", "928744", new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 1));

        Assert.Empty(documents);
        Assert.Equal(3, requests.Count);
        Assert.Equal("POST", requests[0].Method);
        Assert.Contains("test-api-key", handler.Bodies[0]);
        Assert.Equal("Bearer unit-test-token", requests[1].Authorization);
        Assert.Contains("fromDate=2026-09-01T00%3A00%3A00.000", requests[1].Url);
        Assert.Contains("toDate=2026-09-30T23%3A59%3A59.999", requests[1].Url);
        Assert.Equal("Bearer unit-test-token", requests[2].Authorization);
        Assert.Contains("fromDate=2026-10-01T00%3A00%3A00.000", requests[2].Url);
        Assert.Contains("toDate=2026-10-01T23%3A59%3A59.999", requests[2].Url);
    }

    [Fact]
    public async Task Import_MapsReceiptAndSkipsExistingCrossSourceComponent()
    {
        var folder = NewFolder();
        try
        {
            var database = new Database(Path.Combine(folder, "cashdesk.db"));
            database.Initialize();
            var organization = new Organization(Guid.NewGuid(), "ООО ЦОП", "6683009222");
            var location = new Location(Guid.NewGuid(), organization.Id, "Точка", "Асбест");
            database.Save(organization);
            database.Save(location);
            const string fn = "9287440300123456";
            const string serial = "00106900361561";
            const string reg = "0001234567890123";
            database.SaveRegisterBinding(new RegisterBinding(Guid.NewGuid(), organization.Id, location.Id,
                fn, reg, BindingSource.Manual, true, null, null, serial, "Касса"));
            database.UpsertFiscalOperation(new CashOperation("Taxcom.FiscalDocuments", "taxcom-cash", organization.Id,
                location.Id, new DateTimeOffset(2026, 9, 10, 12, 0, 0, TimeSpan.Zero), SourceKind.Fiscal,
                OperationKind.Sale, PaymentKind.Cash, 100m, null, fn, serial, reg, "Касса", 55));

            var handler = new StubHandler((request, _) => request.RequestUri!.AbsolutePath switch
            {
                "/api/auth" => Json("{\"token\":\"Bearer test-token\"}"),
                "/api/rent/v2/organisations/6683009222/kkms" => Json("""
                    {"kkms":[{"kkmRegId":"0001234567890123","fsFactoryNumber":"9287440300123456","kkmFactoryNumber":"00106900361561","kkmInternalName":"Касса","title":"Точка","fiscalDrives":[{"fsFactoryNumber":"9287440300123456"}]}]}
                    """),
                "/api/rent/v2/organisations/6683009222/documents" => Json("""
                    {"documents":[{"transactionDate":"2026-09-10T12:00:00","fiscalSign":"123456789","fiscalDocumentNumber":42,"shiftNum":55,"transactionType":"Кассовый чек","ticket":{"operationType":1,"totalSum":1000,"cashTotalSum":100,"ecashTotalSum":900,"prepaymentSum":0,"postpaymentSum":0,"counterSubmissionSum":0}}]}
                    """),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            });
            using var http = new HttpClient(handler);
            var api = new FirstOfdApiClient(http, "https://universal-api.1-ofd.ru", "test-api-key");

            var result = await new FirstOfdApiImporter(database).ImportAsync(api, organization, organization.TaxId,
                new DateOnly(2026, 9, 10), new DateOnly(2026, 9, 10));

            Assert.Equal(1, result.RegistersRead);
            Assert.Equal(1, result.DocumentsRead);
            Assert.Equal(1, result.OperationsInserted);
            Assert.Equal(1, result.DuplicateOperationsSkipped);
            Assert.Equal(0, result.UnmappedDocuments);
            var day = Assert.Single(database.CanonicalPointDaySummaries(organization.Id, 2026, 9, location.Id));
            Assert.Equal(900m, day.FiscalElectronic);
            var operations = database.Operations(organization.Id);
            Assert.Contains(operations, x => x.Source == FirstOfdApiImporter.Source && x.Payment == PaymentKind.Electronic && x.Amount == 900m);
            Assert.DoesNotContain(operations, x => x.Source == FirstOfdApiImporter.Source && x.Payment == PaymentKind.Cash);
        }
        finally { TryDelete(folder); }
    }

    [Fact]
    public void CredentialStore_EncryptsApiKeyForCurrentWindowsUser()
    {
        var folder = NewFolder();
        var id = Guid.NewGuid();
        const string apiKey = "test-secret-api-key";
        try
        {
            var store = new FirstOfdCredentialStore(folder);
            store.Save(id, new FirstOfdCredentials(apiKey));
            var path = Path.Combine(folder, "secrets", $"firstofd-{id:N}.bin");
            Assert.False(Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(apiKey, StringComparison.Ordinal));
            Assert.Equal(apiKey, store.Load(id)!.ApiKey);
            store.Delete(id);
            Assert.Null(store.Load(id));
        }
        finally { TryDelete(folder); }
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private static string NewFolder()
    {
        var path = Path.Combine(Path.GetTempPath(), "kopcashdesk-firstofd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, true); }
        catch { }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return responder(request, cancellationToken);
        }
    }
}
