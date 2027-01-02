using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Categories.Contracts;
using PersonalFinance.Modules.Integrations.Domain;
using PersonalFinance.Modules.Ledger.Contracts;

namespace PersonalFinance.Modules.Integrations.Application;

public sealed record ImportTemplateResponse(string FileName, byte[] Content)
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
}

/// <summary>An Excel workbook to fill in, with the accounts and categories the person has today to choose from.</summary>
public sealed record GetImportTemplateQuery : IQuery<ImportTemplateResponse>;

internal sealed class GetImportTemplateHandler(ImportReader reader, ICategoryDirectory categories, ISpreadsheets spreadsheets)
    : IQueryHandler<GetImportTemplateQuery, ImportTemplateResponse>
{
    private static readonly string[] Help =
    [
        "Cada fila es un movimiento. El importe va siempre en positivo: el tipo dice si entra o sale.",
        "Elige Tipo, Categoría, Cuenta y Cuenta destino de su lista. Elige primero el tipo: la lista de categorías depende de él.",
        "Transferencia: Cuenta es de donde sale el dinero y Cuenta destino adonde llega. Un pago de tarjeta es una transferencia de tu cuenta a la tarjeta.",
        "Solo una transferencia lleva Cuenta destino, y no lleva categoría ni etiquetas. Las dos cuentas deben ser de la misma moneda.",
        "El importe va en la moneda de la cuenta, con dos decimales como máximo.",
        "Sin categoría, se usan tus reglas de clasificación; si ninguna coincide, la eliges al revisar el archivo.",
        "Nota y Etiquetas son opcionales. Separa las etiquetas con comas.",
        "Puedes añadir filas y volver a subir el archivo: lo que ya está en tus cuentas (misma cuenta, día e importe) no entra dos veces.",
        "Las listas son las de hoy. Si creas una cuenta o una categoría, descarga otra vez la plantilla."
    ];

    public async Task<Result<ImportTemplateResponse>> HandleAsync(GetImportTemplateQuery query, CancellationToken cancellationToken)
    {
        if (reader.Owner is null)
        {
            return ImportErrors.Unauthenticated;
        }

        var choices = new TemplateChoices(await reader.AccountsAsync(cancellationToken), await categories.ListAsync(cancellationToken));
        var accounts = new[] { new SpreadsheetChoices(null, choices.Accounts) };
        SpreadsheetColumn[] columns =
        [
            new(ImportTemplate.Date, 13, SpreadsheetInput.Date),
            new(ImportTemplate.Type, 15, SpreadsheetInput.Choice, [new SpreadsheetChoices(null, [ImportTemplate.Expense, ImportTemplate.Income, ImportTemplate.Transfer])]),
            new(ImportTemplate.Name, 34),
            new(ImportTemplate.Amount, 13, SpreadsheetInput.Amount),
            new(ImportTemplate.Category, 34, SpreadsheetInput.Choice,
                [new SpreadsheetChoices(ImportTemplate.Expense, choices.Categories(false)), new SpreadsheetChoices(ImportTemplate.Income, choices.Categories(true))],
                ImportTemplate.Type),
            new(ImportTemplate.Account, 28, SpreadsheetInput.Choice, accounts),
            new(ImportTemplate.CounterAccount, 28, SpreadsheetInput.Choice, accounts),
            new(ImportTemplate.Note, 34),
            new(ImportTemplate.Labels, 22)
        ];
        return new ImportTemplateResponse("Plantilla_FinanzasHub.xlsx", spreadsheets.WriteForm(new SpreadsheetForm("Movimientos", columns, ImportSession.MaxRows, "Ayuda", Help)));
    }
}

/// <summary>
/// The accounts and categories of the person as the template names them. The same names are offered in its lists
/// and recognised when it comes back.
/// </summary>
public sealed class TemplateChoices(IReadOnlyList<LedgerAccountBalance> accounts, IReadOnlyList<CategoryInfo> categories)
{
    /// <summary>The capital of an investment is moved only by its section.</summary>
    private readonly List<LedgerAccountBalance> _accounts = accounts.Where(account => account.Type != LedgerAccountType.Investment).ToList();

    public IReadOnlyList<string> Accounts => Sorted(_accounts.Select(account => account.Name));

    public IReadOnlyList<string> Categories(bool isIncome) => Sorted(categories.Where(category => IsIncome(category) == isIncome).Select(Label));

    public LedgerAccountBalance? AccountOf(string? name) => TextKey.Find(_accounts, account => account.Name, name);

    public Guid? CategoryOf(bool isIncome, string label) => Find(isIncome, label)?.Id;

    /// <summary>The rows with the names as they are here, and the reason of each one that names something the person does not have.</summary>
    public IReadOnlyList<ParsedRow> Resolve(IReadOnlyList<ParsedRow> rows) => rows.Select(row => row.Error is null ? Resolve(row) : row).ToList();

    private ParsedRow Resolve(ParsedRow row)
    {
        if (AccountOf(row.Account) is not { } account)
        {
            return row with { Error = Missing("cuenta", row.Account) };
        }

        var placed = row with { Account = account.Name, Currency = account.Currency };
        return row.Kind == ImportKind.Transfer ? ResolveTransfer(placed, account) : ResolveCategory(placed);
    }

    private ParsedRow ResolveTransfer(ParsedRow row, LedgerAccountBalance account)
    {
        if (AccountOf(row.CounterAccount) is not { } counter)
        {
            return row with { Error = Missing("cuenta destino", row.CounterAccount!) };
        }

        if (counter.Id == account.Id)
        {
            return row with { Error = "La cuenta y la cuenta destino son la misma." };
        }

        return counter.Currency != account.Currency
            ? row with { Error = "Las cuentas son de distinta moneda: registra esta transferencia en Transacciones." }
            : row with { CounterAccount = counter.Name };
    }

    private ParsedRow ResolveCategory(ParsedRow row)
    {
        var isIncome = row.Kind == ImportKind.Income;
        if (row.Category.Length == 0)
        {
            return row;
        }

        if (Find(isIncome, row.Category) is { } category)
        {
            return row with { Category = Label(category) };
        }

        if (Find(!isIncome, row.Category) is null)
        {
            return row with { Error = Missing("categoría", row.Category) };
        }

        var (isOf, rowIs) = isIncome ? ("gastos", "ingreso") : ("ingresos", "gasto");
        return row with { Error = $"La categoría «{Short(row.Category)}» es de {isOf} y la fila es un {rowIs}." };
    }

    /// <summary>As the list shows it; typed by hand, the name of a subcategory is enough when only one has it.</summary>
    private CategoryInfo? Find(bool isIncome, string label)
    {
        var used = categories.Where(category => IsIncome(category) == isIncome).ToList();
        if (TextKey.Find(used, Label, label) is { } shown)
        {
            return shown;
        }

        var key = TextKey.Of(label);
        var named = used.Where(category => TextKey.Of(category.Name) == key).ToList();
        return named.Count == 1 ? named[0] : null;
    }

    private static bool IsIncome(CategoryInfo category) => category.Use == CategoryUse.Income;

    private static string Label(CategoryInfo category) => category.ParentName is null ? category.Name : $"{category.ParentName} / {category.Name}";

    private static List<string> Sorted(IEnumerable<string> names) => names.Order(StringComparer.InvariantCultureIgnoreCase).ToList();

    private static string Missing(string what, string name) => $"La {what} «{Short(name)}» no existe o está archivada.";

    private static string Short(string name) => name.Length > 80 ? $"{name[..80]}…" : name;
}
