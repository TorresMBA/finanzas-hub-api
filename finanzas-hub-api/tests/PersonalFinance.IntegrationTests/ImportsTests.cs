using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PersonalFinance.Api.Controllers;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.IntegrationTests.Support;

namespace PersonalFinance.IntegrationTests;

/// <summary>Importing a file: what is new, what the ledger already has, and what ends up in it once confirmed.</summary>
[Collection(ApiCollection.Name)]
public class ImportsTests(ApiFixture api)
{
    private static string Url(TestAccount person, string path = "") => $"/api/v1/workspaces/{person.PersonalWorkspaceId}/imports{path}";

    private static Task<HttpResponseMessage> UploadAsync(TestAccount person, string file, Guid? accountId = null, string name = "movimientos.csv")
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(file));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return person.Client.PostAsync(Url(person, $"?fileName={name}{(accountId is null ? string.Empty : $"&accountId={accountId}")}"), content);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static (int Ready, int Pending, int Duplicates, int Invalid, int Imported) Counts(JsonElement detail)
    {
        var counts = detail.GetProperty("counts");
        int Of(string name) => counts.GetProperty(name).GetInt32();
        return (Of("ready"), Of("pending"), Of("duplicates"), Of("invalid"), Of("imported"));
    }

    private static Task<HttpResponseMessage> CommitAsync(TestAccount person, Guid importId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url(person, $"/{importId}/commit"));
        request.Headers.Add(ApiControllerBase.IdempotencyKeyHeader, Guid.NewGuid().ToString());
        return person.Client.SendAsync(request);
    }

    [Fact]
    public async Task A_bank_statement_brings_only_what_the_ledger_does_not_have_and_a_rule_classifies_it()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var bank = (await brian.OpenAccountAsync("Interbank")).Id();
        var streaming = await brian.CategoryIdAsync("Supermercado");
        await brian.SpendAsync(bank, 25m, description: "Bodega", occurredOn: "2026-10-05");
        var rules = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}/categorization-rules";
        Assert.Equal(HttpStatusCode.Created, (await brian.Client.PostAsJsonAsync(rules, new { pattern = "Netflix", categoryId = streaming })).StatusCode);
        Assert.Equal("imports.rule.duplicate", await Accounts.CodeOfAsync(await brian.Client.PostAsJsonAsync(rules, new { pattern = "NETFLIX", categoryId = streaming })));

        const string Statement = "Fecha;Descripción;Cargo;Abono\n05/10/2026;TIENDA XYZ;25,00;\n06/10/2026;NETFLIX.COM;44,90;\n07/10/2026;ABONO HABERES;;1.500,00\nmal;SIN FECHA;1,00;\n";
        Assert.Equal("imports.account_required", await Accounts.CodeOfAsync(await UploadAsync(brian, Statement)));

        // The 25 of the 5th is already in the ledger, typed by hand; Netflix is classified by the rule; the income has no category yet.
        var uploaded = await UploadAsync(brian, Statement, bank);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var detail = await ReadAsync(uploaded);
        var importId = detail.GetProperty("import").Id();
        Assert.Equal(("csv", (1, 1, 1, 1, 0)), (detail.GetProperty("import").GetProperty("format").GetString(), Counts(detail)));
        var netflix = detail.GetProperty("records").EnumerateArray().Single(record => record.GetProperty("description").GetString() == "NETFLIX.COM");
        Assert.Equal((streaming, "ready"), (netflix.GetProperty("categoryId").GetGuid(), netflix.GetProperty("state").GetString()));

        // It is not confirmed while a line has nowhere to go. Nothing reached the ledger.
        Assert.Equal("imports.unresolved", await Accounts.CodeOfAsync(await CommitAsync(brian, importId)));
        Assert.Equal(-25m, await brian.BalanceAsync(bank));

        var incomes = detail.GetProperty("categories").EnumerateArray().Single(category => category.GetProperty("isIncome").GetBoolean());
        var mapped = await brian.Client.PutAsJsonAsync(Url(brian, $"/{importId}/categories/{incomes.Id()}"), new { categoryId = await brian.CategoryIdAsync("Sueldo") });
        Assert.Equal(HttpStatusCode.NoContent, mapped.StatusCode);

        var committed = await ReadAsync(await CommitAsync(brian, importId));
        Assert.Equal(("committed", 2, (0, 0, 1, 1, 2)), (
            committed.GetProperty("import").GetProperty("status").GetString(), committed.GetProperty("import").GetProperty("importedCount").GetInt32(), Counts(committed)));
        Assert.Equal(-25m - 44.90m + 1500m, await brian.BalanceAsync(bank));
        Assert.Equal("imports.already_committed", await Accounts.CodeOfAsync(await CommitAsync(brian, importId)));

        // The same statement again adds nothing: the ledger has it all.
        var again = await ReadAsync(await UploadAsync(brian, Statement, bank));
        Assert.Equal((0, 0, 3, 1, 0), Counts(again));
        Assert.Equal("imports.nothing_to_import", await Accounts.CodeOfAsync(await CommitAsync(brian, again.GetProperty("import").Id())));
        Assert.Equal(HttpStatusCode.NoContent, (await brian.Client.DeleteAsync(Url(brian, $"/{again.GetProperty("import").Id()}"))).StatusCode);
        Assert.Equal(1430.10m, await brian.BalanceAsync(bank));

        // The imported movements are his like any other: he finds them among his transactions.
        Assert.Contains("NETFLIX.COM", (await brian.TransactionsAsync()).Descriptions());

        // Juan cannot see, change or confirm Brian's import, nor import into Brian's account.
        var juan = await api.RegisterWithActiveWorkspaceAsync("Juan");
        Assert.Equal(HttpStatusCode.NotFound, (await juan.Client.GetAsync($"/api/v1/workspaces/{juan.PersonalWorkspaceId}/imports/{importId}")).StatusCode);
        Assert.Equal("imports.account_not_found", await Accounts.CodeOfAsync(await UploadAsync(juan, Statement, bank)));
        Assert.Empty((await juan.Client.GetFromJsonAsync<JsonElement>(rules.Replace(brian.PersonalWorkspaceId.ToString(), juan.PersonalWorkspaceId.ToString()))).EnumerateArray());
    }

    [Fact]
    public async Task A_Bluecoins_export_arrives_with_its_accounts_categories_and_transfers()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var bcp = (await brian.OpenAccountAsync("BCP", 1000m)).Id();

        const string Export = """
            Type,Date,Set Time,Title,Amount,Currency,Exchange Rate,Category Group Name,Category,Account,Notes,Labels,Status
            New Account,2026-09-01 08:00,,Efectivo,200.00,PEN,1,,(New Account),Efectivo,,,
            Expense,2026-10-01 13:20,,"Almuerzo, con equipo",-42.50,PEN,1,Salidas,Menú del día,Efectivo,,trabajo,
            Income,2026-10-02 09:00,,Sueldo octubre,3500.00,PEN,1,Ingresos,Sueldo,bcp,,,
            Transfer,2026-10-03 10:00,,Retiro cajero,-300.00,PEN,1,(Transfer),(Transfer),BCP,,efectivo,
            Transfer,2026-10-03 10:00,,Retiro cajero,300.00,PEN,1,(Transfer),(Transfer),Efectivo,,,
            """;

        var detail = await ReadAsync(await UploadAsync(brian, Export, name: "transactions_list.csv"));
        var importId = detail.GetProperty("import").Id();
        Assert.Equal("bluecoins", detail.GetProperty("import").GetProperty("format").GetString());

        // BCP is recognised by its name. Efectivo is not one of his accounts: only the income, which touches BCP alone, is ready.
        var accounts = detail.GetProperty("accounts").EnumerateArray().ToDictionary(account => account.GetProperty("sourceName").GetString()!, StringComparer.OrdinalIgnoreCase);
        Assert.Equal((bcp, JsonValueKind.Null), (accounts["BCP"].GetProperty("accountId").GetGuid(), accounts["Efectivo"].GetProperty("accountId").ValueKind));
        Assert.Equal((1, 3, 0, 0, 0), Counts(detail));

        // He has "Sueldo" and not "Menú del día": the first is his, the second will be created under its group.
        var categories = detail.GetProperty("categories").EnumerateArray().ToDictionary(category => category.GetProperty("sourceName").GetString()!);
        Assert.Equal((await brian.CategoryIdAsync("Sueldo"), true), (categories["Sueldo"].GetProperty("categoryId").GetGuid(), categories["Menú del día"].GetProperty("create").GetBoolean()));

        var opened = await brian.Client.PutAsJsonAsync(Url(brian, $"/{importId}/accounts/{accounts["Efectivo"].Id()}"), new { createAs = "cash" });
        Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
        var committed = await ReadAsync(await CommitAsync(brian, importId));
        Assert.Equal((0, 0, 0, 0, 4), Counts(committed));

        // The opening balance, the lunch and the withdrawal add up in the new account; the salary and the withdrawal in BCP.
        var cash = (await brian.Client.GetFromJsonAsync<JsonElement>(Books.AccountsUrl(brian.PersonalWorkspaceId))).EnumerateArray()
            .Single(account => account.GetProperty("name").GetString() == "Efectivo");
        Assert.Equal(("cash", 200m - 42.50m + 300m, 1000m + 3500m - 300m), (cash.GetProperty("type").GetString(), cash.Money("balance"), await brian.BalanceAsync(bcp)));

        // A transfer is neither an income nor an expense, its label is left out because here it has none, and the lunch carries its new category and its label.
        var transactions = await brian.TransactionsAsync();
        Assert.Equal((3500m, 42.50m), (transactions.GetProperty("baseTotals").Money("income"), transactions.GetProperty("baseTotals").Money("expense")));
        var lunch = transactions.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("description").GetString() == "Almuerzo, con equipo");
        Assert.Equal(await brian.CategoryIdAsync("Salidas/Menú del día"), lunch.GetProperty("category").GetProperty("id").GetGuid());
        Assert.Contains("trabajo", lunch.GetRawText());

        // Exporting again from Bluecoins, with one more lunch, brings that lunch and nothing else.
        var again = await ReadAsync(await UploadAsync(brian, Export + "\nExpense,2026-10-06 09:00,,Pan,-3.00,PEN,1,Salidas,Menú del día,Efectivo,,,\n", name: "transactions_list.csv"));
        Assert.Equal((1, 0, 4, 0, 0), Counts(again));
    }

    [Fact]
    public async Task A_workbook_that_claims_the_whole_grid_is_refused_without_reading_it()
    {
        using var workbook = new ClosedXML.Excel.XLWorkbook();
        var sheet = workbook.AddWorksheet("Hoja");
        sheet.Cell(1, 1).Value = "Fecha";
        sheet.Cell(1_048_576, 16_384).Value = "x";
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        Assert.Null(await api.ExecuteAsync(services => Task.FromResult(services.GetRequiredService<ISpreadsheets>().ReadFirstSheet(stream.ToArray()))));
    }

    /// <summary>A workbook whose sheet holds exactly this, which Excel would never write.</summary>
    private static byte[] WorkbookOf(string rows)
    {
        using var stream = new MemoryStream();
        using (var workbook = new ClosedXML.Excel.XLWorkbook())
        {
            workbook.AddWorksheet("Hoja").Cell(1, 1).Value = 1;
            workbook.SaveAs(stream);
        }

        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
            using var sheet = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open());
            sheet.Write($"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>{rows}</sheetData></worksheet>");
        }

        return stream.ToArray();
    }

    [Fact]
    public void A_workbook_made_to_bring_the_API_down_does_not()
    {
        var spreadsheets = api.Services.GetRequiredService<ISpreadsheets>();

        // Calculating this formula ends the process, which no exception handler can stop: it is never calculated.
        const int Depth = 50_000;
        Assert.Equal([[string.Empty, "7"]], spreadsheets.ReadFirstSheet(WorkbookOf(
            $"<row r=\"1\"><c r=\"A1\"><f>{new string('(', Depth)}1{new string(')', Depth)}</f></c><c r=\"B1\"><f>3+4</f><v>7</v></c></row>"))!);

        // Millions of cells that compress to a small file are counted before opening it.
        Assert.Null(spreadsheets.ReadFirstSheet(WorkbookOf(string.Concat(Enumerable.Repeat($"<row>{string.Concat(Enumerable.Repeat("<c><v>1</v></c>", 90))}</row>", 6_000)))));
    }

    [Fact]
    public async Task Names_that_differ_in_an_accent_and_lines_that_do_not_fit_are_never_guessed()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var (accented, plain) = ((await brian.OpenAccountAsync("Crédito")).Id(), (await brian.OpenAccountAsync("Credito")).Id());
        const string Header = "Fecha,Tipo,Nombre,Importe,Categoría,Cuenta,Cuenta destino,Nota,Etiquetas\n";

        var detail = await ReadAsync(await UploadAsync(brian, $"{Header}03/12/2026,Gasto,Mercado,80,supermercado,Credito,,,\n03/12/2026,Gasto,Duda,5,Supermercado,Credíto,,,"));
        Assert.Equal((1, 0, 0, 1, 0), Counts(detail));
        var importId = detail.GetProperty("import").Id();

        // The template only names accounts the person has: it opens none.
        var mapping = detail.GetProperty("accounts")[0].Id();
        Assert.Equal("imports.mapping_invalid", await Accounts.CodeOfAsync(await brian.Client.PutAsJsonAsync(Url(brian, $"/{importId}/accounts/{mapping}"), new { createAs = "bank" })));
        await ReadAsync(await CommitAsync(brian, importId));
        Assert.Equal((0m, -80m), (await brian.BalanceAsync(accented), await brian.BalanceAsync(plain)));

        // A bank table with an amount and a category no column could hold.
        var odd = await ReadAsync(await UploadAsync(
            brian, $"Fecha;Descripción;Monto;Categoría\n05/10/2026;Enorme;-99999999999999999999;\n05/10/2026;Larga;-5;{new string('x', 250)}\n05/10/2026;Una;-6;Mercadería\n06/10/2026;Otra;-7;Mercaderia", plain));
        Assert.Equal((3, 1), (Counts(odd).Ready + Counts(odd).Pending, Counts(odd).Invalid));
    }

    [Fact]
    public async Task A_statement_saved_as_an_Excel_workbook_is_read_like_its_csv()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var bcp = (await brian.OpenAccountAsync("BCP", 1000m)).Id();
        var workbook = await api.ExecuteAsync(services => Task.FromResult(services.GetRequiredService<ISpreadsheets>().Write(
        [
            new SpreadsheetSheet("Movimientos", [
                ["Fecha", "Descripción", "Monto"],
                [new DateOnly(2025, 8, 3), "Wong", -54.90m],
                [new DateOnly(2025, 8, 5), "Abono sueldo", 2500m]
            ])
        ])));

        var content = new ByteArrayContent(workbook);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var detail = await ReadAsync(await brian.Client.PostAsync(Url(brian, $"?fileName=extracto.xlsx&accountId={bcp}"), content));

        Assert.Equal(("xlsx", 2, 0), (detail.GetProperty("import").GetProperty("format").GetString(), detail.GetProperty("import").GetProperty("recordCount").GetInt32(), Counts(detail).Invalid));
        var lines = detail.GetProperty("records").EnumerateArray()
            .Select(record => (record.GetProperty("occurredOn").GetString(), record.GetProperty("kind").GetString(), record.GetProperty("amount").GetDecimal()))
            .OrderBy(line => line.Item1).ToList();
        Assert.Equal([("2025-08-03", "expense", 54.90m), ("2025-08-05", "income", 2500m)], lines);
    }

    [Fact]
    public async Task The_template_offers_the_accounts_and_categories_of_its_owner_and_comes_back_filled_in()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var (bcp, cash) = ((await brian.OpenAccountAsync("BCP", 1000m)).Id(), (await brian.OpenAccountAsync("Efectivo")).Id());
        var juan = await api.RegisterWithActiveWorkspaceAsync("Juan");
        await juan.OpenAccountAsync("Cuenta de Juan");

        var template = await brian.Client.GetByteArrayAsync(Url(brian, "/template"));
        Assert.Equal(HttpStatusCode.NotFound, (await juan.Client.GetAsync(Url(brian, "/template"))).StatusCode);

        async Task<JsonElement> FillAsync(params object?[][] rows)
        {
            using var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(template));
            var sheet = workbook.Worksheet(1);
            foreach (var (row, cells) in rows.Index())
            {
                foreach (var (column, value) in cells.Index())
                {
                    sheet.Cell(row + 2, column + 1).Value = ClosedXML.Excel.XLCellValue.FromObject(value);
                }
            }

            using var filled = new MemoryStream();
            workbook.SaveAs(filled);
            var content = new ByteArrayContent(filled.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return await ReadAsync(await brian.Client.PostAsync(Url(brian, "?fileName=plantilla.xlsx"), content));
        }

        // What its lists offer is his, and only his. The sheet to fill in is the first one.
        using (var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(template)))
        {
            Assert.Equal("Cuenta destino", workbook.Worksheet(1).Cell(1, 7).GetString());
            var options = workbook.Worksheet("Listas").CellsUsed().Select(cell => cell.GetString()).ToList();
            Assert.Contains("BCP", options);
            Assert.Contains(options, option => option.EndsWith("Supermercado", StringComparison.Ordinal));
            Assert.DoesNotContain("Cuenta de Juan", options);
        }

        var day = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Unspecified);
        object?[] market = [day, "Gasto", "Mercado", 80.5, "Educación", "BCP", "", "", "casa"];
        object?[] salary = [day, "Ingreso", "Sueldo diciembre", 3000, "Sueldo", "bcp"];
        object?[] withdrawal = [day, "Transferencia", "Retiro", 200, "", "BCP", "Efectivo"];
        object?[] unknown = [day, "Gasto", "Otro", 5, "Educacion", "Cuenta de Juan"];
        object?[] wrongKind = [day, "Gasto", "Otro", 5, "Sueldo", "BCP"];

        // No account has to be chosen nor mapped. A row that names what he does not have says so, and the rest goes in.
        var detail = await FillAsync(unknown, market, salary, withdrawal, wrongKind);
        Assert.Equal(("template", (3, 0, 0, 2, 0)), (detail.GetProperty("import").GetProperty("format").GetString(), Counts(detail)));
        Assert.Equal(
            ["La cuenta «Cuenta de Juan» no existe o está archivada.", "La categoría «Sueldo» es de ingresos y la fila es un gasto."],
            detail.GetProperty("records").EnumerateArray().Select(record => record.GetProperty("error").GetString()).OfType<string>());
        await ReadAsync(await CommitAsync(brian, detail.GetProperty("import").Id()));
        Assert.Equal((1000m - 80.5m + 3000m - 200m, 200m), (await brian.BalanceAsync(bcp), await brian.BalanceAsync(cash)));

        // The same file with one more row, without category: only that row is new, and its category is chosen on screen.
        object?[] bread = [day, "Gasto", "Pan", 3, "", "Efectivo"];
        Assert.Equal((0, 1, 3, 0, 0), Counts(await FillAsync(market, salary, withdrawal, bread)));
    }

    [Fact]
    public async Task Undoing_an_import_voids_all_of_it_at_once_and_it_can_come_in_again()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var (bcp, cash) = ((await brian.OpenAccountAsync("BCP", 1000m)).Id(), (await brian.OpenAccountAsync("Efectivo")).Id());
        await brian.SpendAsync(bcp, 10m, description: "A mano", occurredOn: "2026-12-03");
        const string File = "Fecha,Tipo,Nombre,Importe,Categoría,Cuenta,Cuenta destino,Nota,Etiquetas\n"
            + "03/12/2026,Gasto,Mercado,80,Supermercado,BCP,,,\n03/12/2026,Ingreso,Sueldo,500,Sueldo,BCP,,,\n03/12/2026,Transferencia,Retiro,200,,BCP,Efectivo,,";
        var importId = (await ReadAsync(await UploadAsync(brian, File))).GetProperty("import").Id();

        Task<HttpResponseMessage> UndoAsync(TestAccount person, string key)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Url(person, $"/{importId}/undo"));
            request.Headers.Add(ApiControllerBase.IdempotencyKeyHeader, key);
            return person.Client.SendAsync(request);
        }

        Assert.Equal("imports.not_committed", await Accounts.CodeOfAsync(await UndoAsync(brian, "antes")));
        var undo = (await ReadAsync(await CommitAsync(brian, importId))).GetProperty("undo");
        Assert.Equal((3, JsonValueKind.Null), (undo.GetProperty("movements").GetInt32(), undo.GetProperty("block").ValueKind));

        // Since then one was voided by hand and the transfer got a fee.
        var items = (await brian.TransactionsAsync()).GetProperty("items").EnumerateArray().ToDictionary(item => item.GetProperty("description").GetString()!, item => item.Id());
        await brian.Client.PostAsJsonAsync($"{Books.TransactionsUrl(brian.PersonalWorkspaceId)}/{items["Mercado"]}/void", new { reason = "Error" });
        Assert.Equal(HttpStatusCode.OK, (await brian.EditTransferAsync(items["Retiro"], bcp, cash, 200m, occurredOn: "2026-12-03", fee: 3m)).StatusCode);
        Assert.Equal(1000m - 10m + 500m - 203m, await brian.BalanceAsync(bcp));

        var juan = await api.RegisterWithActiveWorkspaceAsync("Juan");
        Assert.Equal(HttpStatusCode.NotFound, (await UndoAsync(juan, "ajena")).StatusCode);

        // What was registered by hand stays. Asking twice is asking once.
        var undone = await ReadAsync(await UndoAsync(brian, "deshacer"));
        Assert.Equal(HttpStatusCode.OK, (await UndoAsync(brian, "deshacer")).StatusCode);
        Assert.Equal("undone", undone.GetProperty("import").GetProperty("status").GetString());
        Assert.All(undone.GetProperty("records").EnumerateArray(), record => Assert.Equal("undone", record.GetProperty("state").GetString()));
        Assert.Equal((990m, 0m), (await brian.BalanceAsync(bcp), await brian.BalanceAsync(cash)));
        Assert.Equal("imports.not_committed", await Accounts.CodeOfAsync(await UndoAsync(brian, "otra vez")));
        Assert.Equal("imports.already_committed", await Accounts.CodeOfAsync(await CommitAsync(brian, importId)));

        // Nothing of it is in the ledger, so the same file is all new.
        Assert.Equal((3, 0, 0, 0, 0), Counts(await ReadAsync(await UploadAsync(brian, File))));
    }

    [Fact]
    public async Task A_rule_written_during_the_review_classifies_the_lines_still_without_category_and_leaves_the_rest_alone()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var bank = (await brian.OpenAccountAsync("Interbank")).Id();
        const string Statement = "Fecha;Descripción;Cargo;Abono\n06/10/2026;NETFLIX.COM;44,90;\n08/10/2026;NETFLIX ADICIONAL;10,00;\n";
        var detail = await ReadAsync(await UploadAsync(brian, Statement, bank));
        var importId = detail.GetProperty("import").Id();
        Assert.Equal((0, 2), (Counts(detail).Ready, Counts(detail).Pending));

        // One line is classified by hand under Restaurantes; then a rule for Netflix is written.
        var extra = detail.GetProperty("records").EnumerateArray().Single(record => record.GetProperty("description").GetString() == "NETFLIX ADICIONAL").Id();
        var dining = await brian.CategoryIdAsync("Restaurantes y delivery");
        Assert.Equal(HttpStatusCode.NoContent, (await brian.Client.PatchAsJsonAsync(Url(brian, $"/{importId}/records/{extra}"), new { categoryId = dining })).StatusCode);
        var leisure = await brian.CategoryIdAsync("Suscripciones y ocio");
        Assert.Equal(HttpStatusCode.Created, (await brian.Client.PostAsJsonAsync(
            $"/api/v1/workspaces/{brian.PersonalWorkspaceId}/categorization-rules", new { pattern = "Netflix", categoryId = leisure })).StatusCode);

        var reapplied = await ReadAsync(await brian.Client.PostAsync(Url(brian, $"/{importId}/reapply-rules"), null));
        var categories = reapplied.GetProperty("records").EnumerateArray()
            .ToDictionary(record => record.GetProperty("description").GetString()!, record => record.GetProperty("categoryId").GetGuid());
        Assert.Equal((leisure, dining), (categories["NETFLIX.COM"], categories["NETFLIX ADICIONAL"]));
        Assert.Equal((2, 0), (Counts(reapplied).Ready, Counts(reapplied).Pending));

        var juan = await api.RegisterWithActiveWorkspaceAsync("Juan");
        Assert.Equal(HttpStatusCode.NotFound, (await juan.Client.PostAsync($"/api/v1/workspaces/{juan.PersonalWorkspaceId}/imports/{importId}/reapply-rules", null)).StatusCode);
    }
}
