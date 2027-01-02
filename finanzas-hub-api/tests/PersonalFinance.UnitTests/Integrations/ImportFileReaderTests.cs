using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.UnitTests.Integrations;

public class ImportFileReaderTests
{
    private static readonly string[] TemplateHeader = ["Fecha", "Tipo", "Nombre", "Importe", "Categoría", "Cuenta", "Cuenta destino", "Nota", "Etiquetas"];

    [Fact]
    public void The_template_has_a_whole_movement_in_each_row_and_says_why_a_row_cannot_be_used()
    {
        var rows = ImportFileReader.ReadTemplate(
        [
            TemplateHeader,
            ["2026-12-03", "Gasto", "Almuerzo", "42.5", "Comida / Restaurantes", "BCP", "", "con equipo", "trabajo, viaje largo"],
            ["", "", "", "", "", "", "", "", ""],
            ["04/12/2026", "transferencia", "", "0.30000000000000004", "", "BCP", "Efectivo", "", ""],
            ["2026-12-05", "Pago", "x", "1", "", "BCP", "", "", ""],
            ["hoy", "Gasto", "x", "1", "", "BCP", "", "", ""],
            ["2026-12-05", "Gasto", "x", "-1", "", "BCP", "", "", ""],
            ["2026-12-05", "Gasto", "x", "1.005", "", "BCP", "", "", ""],
            ["2026-12-05", "Gasto", "x", "1E+20", "", "BCP", "", "", ""],
            ["2026-12-05", "Gasto", "", "1", "", "BCP", "", "", ""],
            ["2026-12-05", "Gasto", "x", "1", "", "", "", "", ""],
            ["2026-12-05", "Transferencia", "x", "1", "", "BCP", "", "", ""],
            ["2026-12-05", "Ingreso", "x", "1", "", "BCP", "Efectivo", "", ""]
        ])!;

        var (lunch, transfer) = (rows[0], rows[1]);
        Assert.Equal(
            (2, ImportKind.Expense, new DateOnly(2026, 12, 3), 42.5m, "Almuerzo", "Comida / Restaurantes", "BCP", "con equipo", null),
            (lunch.Line, lunch.Kind, lunch.OccurredOn!.Value, lunch.Amount, lunch.Description, lunch.Category, lunch.Account, lunch.Note, lunch.Error));
        Assert.Equal(["trabajo", "viaje-largo"], lunch.Labels);

        // The empty row does not move the number of the next ones: it is the one Excel shows.
        Assert.Equal(
            (4, ImportKind.Transfer, new DateOnly(2026, 12, 4), 0.30m, "BCP", "Efectivo", null),
            (transfer.Line, transfer.Kind, transfer.OccurredOn!.Value, transfer.Amount, transfer.Account, transfer.CounterAccount, transfer.Error));
        Assert.Equal(
            [
                "El tipo debe ser Gasto, Ingreso o Transferencia.", "Fecha vacía o no reconocida.", "El importe va en positivo: el tipo ya dice si entra o sale.",
                "El importe lleva como máximo dos decimales.", "El importe es demasiado grande.", "Falta el nombre.", "Falta la cuenta.",
                "A la transferencia le falta la cuenta destino.", "Solo una transferencia lleva cuenta destino."
            ],
            rows.Skip(2).Select(row => row.Error));
    }

    [Theory]
    [InlineData("Fecha,Tipo,Nombre,Importe,Categoría,Cuenta,Cuenta destino,Nota,Etiquetas\n03/12/2026,Gasto,Pan,3,,BCP,,,", ImportFormat.Template)]
    [InlineData("Tipo,Fecha,Hora,Nombre,Monto,Moneda,Tipo de cambio,Tipo de categoría,Categoría,Cuenta,Notas,Etiquetas\nGastos,2026-12-03,,Pan,-3,PEN,1,Comida,Pan,BCP,,", ImportFormat.Bluecoins)]
    [InlineData("Fecha;Tipo;Descripción;Importe;Cuenta\n03/12/2026;Compra;Pan;-3,00;123", ImportFormat.Csv)]
    [InlineData("<OFX><CURDEF>PEN<STMTTRN><DTPOSTED>20261203<TRNAMT>-3<NAME>Pan</STMTTRN></OFX>", ImportFormat.Ofx)]
    public void No_format_is_taken_for_the_template(string file, ImportFormat format) => Assert.Equal(format, ImportFileReader.Read(file).Value.Format);

    [Fact]
    public void A_Bluecoins_export_keeps_its_accounts_and_categories_and_joins_the_two_lines_of_a_transfer()
    {
        const string File = """"
            (1)Type,(2)Date,(3)Item or Payee,(4)Amount,(5)Currency,(6)ConversionRate,(7)Parent Category,(8)Category,(9)Account Type,(10)Account,(11)Notes,(12) Label,(13) Status
            New Account,2026-09-01 08:00,Efectivo,200.00,PEN,1,,(New Account),Cash,Efectivo,,,
            e,2026-10-01 13:20,"Almuerzo, con ""el equipo""",-42.50,PEN,1,Comida,Restaurantes,Cash,Efectivo,una nota,"trabajo, viaje largo",
            Income,2026-10-02,Sueldo,"3,500.00",PEN,1,Ingresos,Sueldo,Bank,BCP,,,
            Transfer,2026-10-03 10:00,Retiro,-300,PEN,1,(Transfer),(Transfer),Bank,BCP,,,
            Transfer,2026-10-03 10:00,Retiro,300,PEN,1,(Transfer),(Transfer),Cash,Efectivo,,,
            Expense,sin fecha,Algo,-5,PEN,1,Comida,Restaurantes,Cash,Efectivo,,,
            Transfer,2026-10-05,Suelta,-10,PEN,1,,,Bank,BCP,,,
            """";

        var parsed = ImportFileReader.Read(File).Value;

        Assert.Equal(ImportFormat.Bluecoins, parsed.Format);
        Assert.Equal(
            [(ImportKind.OpeningBalance, 200m), (ImportKind.Expense, 42.50m), (ImportKind.Income, 3500m), (ImportKind.Transfer, 300m), (ImportKind.Expense, 5m), (ImportKind.Transfer, 10m)],
            parsed.Rows.Select(row => (row.Kind, row.Amount)));

        var lunch = parsed.Rows[1];
        Assert.Equal(("Almuerzo, con \"el equipo\"", "Efectivo", "Comida", "Restaurantes", "una nota"), (lunch.Description, lunch.Account, lunch.CategoryGroup, lunch.Category, lunch.Note));
        Assert.Equal((new DateOnly(2026, 10, 1), "PEN"), (lunch.OccurredOn, lunch.Currency));
        Assert.Equal(["trabajo", "viaje-largo"], lunch.Labels);

        // The two lines of the withdrawal are one transfer, from the account the money left.
        var transfer = parsed.Rows[3];
        Assert.Equal(("BCP", "Efectivo", null, null), (transfer.Account, transfer.CounterAccount, transfer.CounterAmount, transfer.Error));

        // What cannot be read stays, with its reason.
        Assert.Equal(["Fecha no reconocida.", "Transferencia sin su otra mitad en el archivo."], parsed.Rows.Skip(4).Select(row => row.Error));
    }

    [Fact]
    public void A_Bluecoins_export_in_Spanish_is_not_a_bank_table_and_a_transfer_without_its_half_does_not_shift_the_rest()
    {
        const string File = """
            "Tipo","Fecha","Fijar hora","Nombre","Monto","Moneda","Tipo de cambio","Tipo de categoría","Categoría","Cuenta","Notas","Agrupación","Etiquetas","Estado"
            "Balance inicial","2026-01-02 8:00:00","8:00","Efectivo","200.00","PEN","1.0","(Cuenta nueva)","(Cuenta nueva)","Efectivo","","","","Ninguno"
            "Transferir","2026-01-03 9:00:00","9:00","A la oculta","-15.00","PEN","1.0","(Transferir)","(Transferir)","Banco","","","","Ninguno"
            "Transferir","2026-01-04 9:00:00","9:00","Retiro","-50.00","PEN","1.0","(Transferir)","(Transferir)","Banco","","","","Ninguno"
            "Transferir","2026-01-04 9:00:00","9:00","Retiro","50.00","PEN","1.0","(Transferir)","(Transferir)","Efectivo","","","","Ninguno"
            "Transferir","2026-01-05 9:00:00","9:00","Cambio","10.00","USD","0.25","(Transferir)","(Transferir)","Ahorro","","","","Ninguno"
            "Transferir","2026-01-05 9:00:00","9:00","Cambio","-40.00","PEN","1.0","(Transferir)","(Transferir)","Banco","","","","Ninguno"
            "Gastos","2026-01-06 9:00:00","9:00","Suscripción","-8.50","USD","0.25","Ocio","Internet","Banco","anual","","viaje","Ninguno"
            "Ingresos","2026-01-07 9:00:00","9:00","Sueldo","3500.00","PEN","1.0","Ingresos","Sueldo","Banco","","","","Conciliado"
            """;

        var parsed = ImportFileReader.Read(File).Value;

        Assert.Equal(ImportFormat.Bluecoins, parsed.Format);
        Assert.Equal(
            [
                (ImportKind.OpeningBalance, 200m, "Efectivo", null, null), (ImportKind.Transfer, 15m, "Banco", null, "Transferencia sin su otra mitad en el archivo."),
                (ImportKind.Transfer, 50m, "Banco", "Efectivo", null), (ImportKind.Transfer, 40m, "Banco", "Ahorro", null),
                (ImportKind.Expense, 34m, "Banco", null, null), (ImportKind.Income, 3500m, "Banco", null, null)
            ],
            parsed.Rows.Select(row => (row.Kind, row.Amount, row.Account, row.CounterAccount, row.Error)));
        Assert.Equal((10m, "PEN"), (parsed.Rows[3].CounterAmount, parsed.Rows[3].Currency));

        // Paid in dollars from an account in soles: 8.50 at 0.25 dollars per sol took 34 soles out of it.
        var subscription = parsed.Rows[4];
        Assert.Equal(("PEN", "USD 8.50. anual", "Ocio", "Internet"), (subscription.Currency, subscription.Note, subscription.CategoryGroup, subscription.Category));
    }

    [Fact]
    public void A_bank_table_is_read_whatever_its_separator_its_dates_and_the_way_it_writes_amounts()
    {
        const string File = "Fecha;Descripción;Cargo;Abono\n05/10/2026;TIENDA XYZ;25,00;\n13/10/2026;ABONO HABERES;;1.500,00\n14/10/2026;SIN MONTO;;\n";

        var parsed = ImportFileReader.Read(File).Value;

        Assert.Equal(ImportFormat.Csv, parsed.Format);
        Assert.Equal(
            [(ImportKind.Expense, 25m, (DateOnly?)new DateOnly(2026, 10, 5), null), (ImportKind.Income, 1500m, new DateOnly(2026, 10, 13), null), (ImportKind.Expense, 0m, new DateOnly(2026, 10, 14), "Monto vacío, en cero o demasiado grande.")],
            parsed.Rows.Select(row => (row.Kind, row.Amount, row.OccurredOn, row.Error)));

        // Three decimals may be thousands, and more are no amount: neither is rounded to something else.
        var doubtful = ImportFileReader.Read("Fecha;Descripción;Monto\n05/10/2026;Alquiler;-1.234\n05/10/2026;Otro;-10.5551\n05/10/2026;De Excel;-0.30000000000000004").Value.Rows;
        Assert.Equal([false, false, true], doubtful.Select(row => row.Error is null));
        Assert.Equal(0.30m, doubtful[2].Amount);

        // One date that only reads month first turns the whole file to month first.
        var american = ImportFileReader.Read("Date,Description,Amount\n10/05/2026,Coffee,-4.50\n10/13/2026,Refund,4.50\n").Value;
        Assert.Equal([new DateOnly(2026, 10, 5), new DateOnly(2026, 10, 13)], american.Rows.Select(row => row.OccurredOn!.Value));
        Assert.Equal([ImportKind.Expense, ImportKind.Income], american.Rows.Select(row => row.Kind));

        Assert.Equal("imports.format_not_recognized", ImportFileReader.Read("Nombre,Edad\nBrian,30\n").Error.Code);
        Assert.Equal(
            [1234.56m, 1234.56m, 1234m, 45.9m, -12m, -12.5m, 0.5m],
            new[] { "1,234.56", "S/ 1.234,56", "1,234", "45.90", "(12.00)", "-12,5", ".50" }.Select(text => ImportFileReader.ParseAmount(text)!.Value));
    }

    [Fact]
    public void An_OFX_statement_gives_one_line_per_transaction_with_the_sign_as_the_kind()
    {
        const string File = """
            OFXHEADER:100
            <OFX><BANKMSGSRSV1><STMTTRNRS><STMTRS><CURDEF>PEN
            <BANKTRANLIST>
            <STMTTRN><TRNTYPE>DEBIT<DTPOSTED>20261005120000<TRNAMT>-25.00<FITID>1<NAME>TIENDA XYZ<MEMO>Compra con tarjeta
            <STMTTRN><TRNTYPE>CREDIT<DTPOSTED>20261006<TRNAMT>1500.00<FITID>2<NAME>ABONO HABERES</STMTTRN>
            </BANKTRANLIST></STMTRS></STMTTRNRS></BANKMSGSRSV1></OFX>
            """;

        var parsed = ImportFileReader.Read(File).Value;

        Assert.Equal(ImportFormat.Ofx, parsed.Format);
        Assert.Equal(
            [(ImportKind.Expense, 25m, "TIENDA XYZ", "Compra con tarjeta", "PEN"), (ImportKind.Income, 1500m, "ABONO HABERES", null, "PEN")],
            parsed.Rows.Select(row => (row.Kind, row.Amount, row.Description, row.Note, row.Currency)));
        Assert.Equal([new DateOnly(2026, 10, 5), new DateOnly(2026, 10, 6)], parsed.Rows.Select(row => row.OccurredOn!.Value));
    }
}
