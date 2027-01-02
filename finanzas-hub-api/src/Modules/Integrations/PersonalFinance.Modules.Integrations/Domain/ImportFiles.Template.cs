using System.Globalization;

namespace PersonalFinance.Modules.Integrations.Domain;

/// <summary>The columns and the words of the template the person fills in. What writes it and what reads it share them.</summary>
public static class ImportTemplate
{
    public const string Date = "Fecha";
    public const string Type = "Tipo";
    public const string Name = "Nombre";
    public const string Amount = "Importe";
    public const string Category = "Categoría";
    public const string Account = "Cuenta";
    public const string CounterAccount = "Cuenta destino";
    public const string Note = "Nota";
    public const string Labels = "Etiquetas";

    public const string Expense = "Gasto";
    public const string Income = "Ingreso";
    public const string Transfer = "Transferencia";
}

public static partial class ImportFileReader
{
    private const decimal MaxTemplateAmount = 999_999_999_999.99m;

    /// <summary>
    /// The rows of the template of this application, or null when the table is something else. It is told apart by
    /// "Cuenta destino", a column no bank and no export of Bluecoins has: each row is a whole movement, transfers too.
    /// </summary>
    public static IReadOnlyList<ParsedRow>? ReadTemplate(IReadOnlyList<IReadOnlyList<string>> table)
    {
        if (table.Count == 0)
        {
            return null;
        }

        var header = table[0].Select(HeaderKey).ToList();
        int Column(string name) => header.IndexOf(TextKey.Of(name));
        string[] required = [ImportTemplate.Date, ImportTemplate.Type, ImportTemplate.Amount, ImportTemplate.Account, ImportTemplate.CounterAccount];
        return required.Any(name => Column(name) < 0)
            ? null
            : table.Index().Skip(1).Where(row => row.Item.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                .Select(row => ReadTemplateRow(row.Index + 1, name => Column(name) is >= 0 and var at && at < row.Item.Count ? row.Item[at].Trim() : string.Empty))
                .ToList();
    }

    private static ParsedRow ReadTemplateRow(int line, Func<string, string> cell)
    {
        ImportKind? kind = TextKey.Of(cell(ImportTemplate.Type)) switch
        {
            "gasto" => ImportKind.Expense,
            "ingreso" => ImportKind.Income,
            "transferencia" => ImportKind.Transfer,
            _ => null
        };
        var day = ParseDate(cell(ImportTemplate.Date), dayFirst: true);
        var amount = TemplateAmount(cell(ImportTemplate.Amount));
        var name = Cut(cell(ImportTemplate.Name), 120);
        var account = Cut(cell(ImportTemplate.Account), 200) ?? string.Empty;
        var counterAccount = Cut(cell(ImportTemplate.CounterAccount), 200);
        var isTransfer = kind == ImportKind.Transfer;

        // A row with an error is only shown: its amount is then whatever fits.
        var shown = Math.Min(decimal.Round(Math.Abs(amount ?? 0), 2), MaxTemplateAmount);
        return new ParsedRow(
            line, kind ?? ImportKind.Expense, day, shown, null, null, name ?? (isTransfer ? ImportTemplate.Transfer : "Sin nombre"), Cut(cell(ImportTemplate.Note), 500),
            account, counterAccount, null, isTransfer ? string.Empty : Cut(cell(ImportTemplate.Category), 200) ?? string.Empty,
            ImportLabels.Clean(cell(ImportTemplate.Labels).Replace(';', ',').Split(',')),
            BasicsError(kind, day) ?? AmountError(amount) ?? NamesError(isTransfer, name, account, counterAccount));
    }

    private static string? BasicsError(ImportKind? kind, DateOnly? day)
    {
        if (kind is null)
        {
            return "El tipo debe ser Gasto, Ingreso o Transferencia.";
        }

        return day is null ? "Fecha vacía o no reconocida." : null;
    }

    private static string? NamesError(bool isTransfer, string? name, string account, string? counterAccount)
    {
        if (name is null && !isTransfer)
        {
            return "Falta el nombre.";
        }

        if (account.Length == 0)
        {
            return "Falta la cuenta.";
        }

        return (isTransfer, counterAccount) switch
        {
            (true, null) => "A la transferencia le falta la cuenta destino.",
            (false, not null) => "Solo una transferencia lleva cuenta destino.",
            _ => null
        };
    }

    /// <summary>A number of Excel comes as it is stored, maybe with an exponent; one typed in a CSV, as the person writes it.</summary>
    private static decimal? TemplateAmount(string text)
    {
        const NumberStyles Stored = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        if (decimal.TryParse(text, Stored, CultureInfo.InvariantCulture, out var number))
        {
            return number;
        }

        return text.Contains("E+", StringComparison.Ordinal) ? null : ParseAmount(text);
    }

    /// <summary>The sum of two cells of Excel may carry noise far beyond the cents; anything nearer is a typing mistake.</summary>
    private static string? AmountError(decimal? amount) => amount switch
    {
        null or 0 => "Importe vacío o en cero.",
        < 0 => "El importe va en positivo: el tipo ya dice si entra o sale.",
        > MaxTemplateAmount => "El importe es demasiado grande.",
        { } value when Math.Abs(value - decimal.Round(value, 2)) > 0.000001m || decimal.Round(value, 2) == 0 => "El importe lleva como máximo dos decimales.",
        _ => null
    };
}
