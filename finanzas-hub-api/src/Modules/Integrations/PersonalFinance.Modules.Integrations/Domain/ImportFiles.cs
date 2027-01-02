using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PersonalFinance.BuildingBlocks.Domain;

namespace PersonalFinance.Modules.Integrations.Domain;

public enum ImportFormat
{
    /// <summary>A statement from a bank as a table: a date, a description and an amount (or a charge and a deposit).</summary>
    Csv,

    /// <summary>The export of the Bluecoins mobile app: it brings its own accounts, categories and transfers.</summary>
    Bluecoins,

    /// <summary>The statement format most banks offer to download.</summary>
    Ofx,

    /// <summary>A bank statement as an Excel workbook: its first sheet is read like a CSV table.</summary>
    Xlsx,

    /// <summary>The template of this application, filled in by the person with their own accounts and categories.</summary>
    Template
}

public enum ImportKind
{
    Income,
    Expense,
    Transfer,

    /// <summary>The balance an account started with in the application the file comes from.</summary>
    OpeningBalance
}

/// <summary>One movement as the file states it, before deciding where it goes.</summary>
/// <param name="Line">Where it is in the file, counting the header as line 1.</param>
/// <param name="Amount">Positive. For an opening balance it carries its sign.</param>
/// <param name="CounterAmount">What arrives in the destination of a transfer when it is not what left.</param>
/// <param name="Account">The name of the account in the file; empty when the file is of a single account.</param>
/// <param name="Error">Why the line cannot be imported. The other fields are then whatever could be read.</param>
public sealed record ParsedRow(
    int Line, ImportKind Kind, DateOnly? OccurredOn, decimal Amount, decimal? CounterAmount, string? Currency, string Description, string? Note, string Account,
    string? CounterAccount, string? CategoryGroup, string Category, IReadOnlyList<string> Labels, string? Error);

public sealed record ParsedFile(ImportFormat Format, IReadOnlyList<ParsedRow> Rows);

public static class ImportLabels
{
    /// <summary>The labels of another application as names a tag can have here, as many as a movement takes.</summary>
    public static List<string> Clean(IEnumerable<string> labels) => labels
        .Select(label => new string(label.Trim().Replace(' ', '-').Where(character => char.IsLetterOrDigit(character) || character is '-' or '_').ToArray()))
        .Where(label => label.Length is > 0 and <= 40)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(10)
        .ToList();
}

/// <summary>
/// Reads a file of movements. It recognises by itself an OFX statement, the export of Bluecoins and a table from
/// a bank. A line it cannot make sense of stays in the result with its reason, so the person sees what was left out.
/// </summary>
public static partial class ImportFileReader
{
    public static readonly Error NotRecognized = Error.Validation(
        "imports.format_not_recognized",
        "The file is not an OFX statement, a Bluecoins export or a table with a date, a description and an amount.");

    public static Result<ParsedFile> Read(string text)
    {
        if (text.Contains("<OFX", StringComparison.OrdinalIgnoreCase) || text.Contains("OFXHEADER", StringComparison.OrdinalIgnoreCase))
        {
            return new ParsedFile(ImportFormat.Ofx, ReadOfx(text));
        }

        var firstLine = text.AsSpan().TrimStart().ToString().Split('\n', 2)[0];
        var delimiter = new[] { ',', ';', '\t', '|' }.MaxBy(candidate => firstLine.Count(character => character == candidate));
        var table = Table(text, delimiter);
        if (table.Count < 2)
        {
            return NotRecognized;
        }

        // Before Bluecoins: the template has its columns too, and one more that it never has.
        if (ReadTemplate(table) is { } template)
        {
            return new ParsedFile(ImportFormat.Template, template);
        }

        var header = table[0].Select(HeaderKey).ToList();
        int Column(params string[] names) => header.FindIndex(name => names.Contains(name));

        var bluecoins = new BluecoinsCsv(table, Column);
        if (bluecoins.IsRecognized)
        {
            return new ParsedFile(ImportFormat.Bluecoins, bluecoins.ReadRows());
        }

        var rows = ReadTable(table, Column);
        return rows is null ? NotRecognized : new ParsedFile(ImportFormat.Csv, rows);
    }

    // --- A table from a bank.

    private static List<ParsedRow>? ReadTable(List<List<string>> table, Func<string[], int> column)
    {
        var date = column(["fecha", "date", "fecha operacion", "fecha de operacion", "fecha movimiento", "fecha de movimiento", "fecha proceso", "fecha valor"]);
        var description = column(["descripcion", "description", "concepto", "detalle", "glosa", "movimiento", "referencia", "memo", "payee"]);
        var amount = column(["monto", "importe", "amount", "valor"]);
        var charge = column(["cargo", "cargos", "debito", "debe", "debit", "retiro", "retiros", "egreso"]);
        var deposit = column(["abono", "abonos", "credito", "haber", "credit", "deposito", "depositos", "ingreso"]);
        if (date < 0 || (amount < 0 && charge < 0 && deposit < 0))
        {
            return null;
        }

        var (category, currency) = (column(["categoria", "category"]), column(["moneda", "currency", "divisa"]));
        var dayFirst = DayFirst(table.Skip(1).Select(cells => Cell(cells, date)));
        return table.Index().Skip(1).Select(row =>
        {
            var cells = row.Item;
            var signed = amount >= 0 ? StatementAmount(Cell(cells, amount)) : (StatementAmount(Cell(cells, deposit)) ?? 0) - Math.Abs(StatementAmount(Cell(cells, charge)) ?? 0);
            var day = ParseDate(Cell(cells, date), dayFirst);
            return new ParsedRow(
                row.Index + 1, signed > 0 ? ImportKind.Income : ImportKind.Expense, day, Cents(signed), null, CurrencyOf(Cell(cells, currency)),
                Cut(Cell(cells, description), 120) ?? "Movimiento importado", null, string.Empty, null, null, Cut(Cell(cells, category), 200) ?? string.Empty, [],
                day is null ? "Fecha no reconocida." : StatementError(signed, signed?.Scale == 3));
        }).ToList();
    }

    /// <summary>Null for one that is beyond money, like one that is not there.</summary>
    private static decimal? StatementAmount(string text) => ParseAmount(text) is { } value && Math.Abs(value) <= MaxAmount ? value : null;

    private static decimal Cents(decimal? signed) => decimal.Round(Math.Abs(signed ?? 0), 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// With exactly three decimals, "1.234" may be a thousand or one: it is not guessed. The sum of two cells of Excel
    /// may carry noise far beyond the cents, and that is not a mistake.
    /// </summary>
    private static string? StatementError(decimal? signed, bool isAmbiguous)
    {
        if (signed is not { } value || Cents(value) == 0)
        {
            return "Monto vacío, en cero o demasiado grande.";
        }

        return isAmbiguous || Math.Abs(Math.Abs(value) - Cents(value)) > 0.000001m ? "El monto tiene más de dos decimales: escríbelo sin separador de miles." : null;
    }

    // --- OFX.

    [GeneratedRegex(@"<STMTTRN>(.*?)(?=<STMTTRN>|</STMTTRN>|</BANKTRANLIST>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex OfxTransaction();

    private static List<ParsedRow> ReadOfx(string text)
    {
        static string Tag(string block, string name) =>
            Regex.Match(block, $@"<{name}>([^<\r\n]*)", RegexOptions.IgnoreCase) is { Success: true } match ? match.Groups[1].Value.Trim() : string.Empty;

        var currency = CurrencyOf(Tag(text, "CURDEF"));
        return OfxTransaction().Matches(text).Index().Select(found =>
        {
            var block = found.Item.Groups[1].Value;
            var signed = StatementAmount(Tag(block, "TRNAMT"));
            var posted = Tag(block, "DTPOSTED");
            DateOnly? day = posted.Length >= 8 && DateOnly.TryParseExact(posted[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
            var (name, memo) = (Tag(block, "NAME"), Tag(block, "MEMO"));
            return new ParsedRow(
                found.Index + 1, signed > 0 ? ImportKind.Income : ImportKind.Expense, day, Cents(signed), null, currency,
                Cut(name.Length > 0 ? name : memo, 120) ?? "Movimiento importado", name.Length > 0 ? Cut(memo, 500) : null, string.Empty, null, null, string.Empty, [],
                day is null ? "Fecha no reconocida." : StatementError(signed, isAmbiguous: false));
        }).ToList();
    }

    // --- Cells.

    /// <summary>Splits a delimited text into rows of cells. A quoted cell may hold the delimiter, a line break or a doubled quote.</summary>
    private static List<List<string>> Table(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        void EndRow()
        {
            cells.Add(cell.ToString().Trim());
            cell.Clear();
            if (cells.Any(value => value.Length > 0))
            {
                rows.Add(cells);
            }

            cells = [];
        }

        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '"')
            {
                if (quoted && index + 1 < text.Length && text[index + 1] == '"')
                {
                    cell.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == delimiter && !quoted)
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
            }
            else if (character == '\n' && !quoted)
            {
                EndRow();
            }
            else if (character != '\r' && character != '﻿')
            {
                cell.Append(character);
            }
        }

        EndRow();
        return rows;
    }

    private static string Cell(List<string> cells, int column) => column >= 0 && column < cells.Count ? cells[column] : string.Empty;

    [GeneratedRegex(@"^\(\d+\)\s*")]
    private static partial Regex Numbered();

    /// <summary>A header as it is compared: Bluecoins numbers its columns ("(2)Date") and banks write them with accents.</summary>
    private static string HeaderKey(string header) => TextKey.Of(Numbered().Replace(header.Trim(), string.Empty));

    private static string? Cut(string text, int length)
    {
        var clean = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? null : clean.Length > length ? clean[..length] : clean;
    }

    private static string? CurrencyOf(string code) => code.Trim().ToUpperInvariant() is { Length: 3 } valid && valid.All(char.IsAsciiLetter) ? valid : null;

    /// <summary>"1,234.56", "1.234,56", "S/ 45.90", "(12.00)" and "-12" are all amounts: the last separator is the decimal one.</summary>
    public static decimal? ParseAmount(string text)
    {
        var negative = text.Contains('-') || (text.Contains('(') && text.Contains(')'));
        var digits = new string(text.Where(character => char.IsAsciiDigit(character) || character is '.' or ',').ToArray()).TrimEnd('.', ',');
        if (digits.Length == 0)
        {
            return null;
        }

        // With both separators the last one is the decimal one. A lone comma before exactly three digits, or a
        // separator that repeats, only groups thousands.
        var last = digits.LastIndexOfAny(['.', ',']);
        var both = digits.Contains('.') && digits.Contains(',');
        var isDecimal = last >= 0 && (both || (digits.Count(character => character == digits[last]) == 1 && !(digits[last] == ',' && digits.Length - last - 1 == 3)));
        var whole = new string((isDecimal ? digits[..last] : digits).Where(char.IsAsciiDigit).ToArray());
        var number = isDecimal ? $"{(whole.Length == 0 ? "0" : whole)}.{digits[(last + 1)..]}" : whole;
        return decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? (negative ? -value : value) : null;
    }

    [GeneratedRegex(@"^\s*(\d{1,4})[/\-.](\d{1,2})[/\-.](\d{1,4})")]
    private static partial Regex DateParts();

    /// <summary>Whether "03/04/2026" is the 3rd of April: yes, unless some date of the file can only be read month first.</summary>
    private static bool DayFirst(IEnumerable<string> dates) => !dates
        .Select(date => DateParts().Match(date))
        .Any(match => match.Success && match.Groups[1].Length <= 2 && int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) <= 12
            && int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) > 12);

    private static DateOnly? ParseDate(string text, bool dayFirst)
    {
        if (DateParts().Match(text) is not { Success: true } match)
        {
            return null;
        }

        var (first, second, third) = (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));
        var (year, month, day) = match.Groups[1].Length == 4 ? (first, second, third) : dayFirst ? (third, second, first) : (third, first, second);
        year = year < 100 ? 2000 + year : year;
        return year is >= 1990 and <= 2100 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;
    }
}

/// <summary>A text as it is compared: without accents, upper case or repeated spaces.</summary>
public static class TextKey
{
    public static string Of(string? text)
    {
        var plain = new string((text ?? string.Empty).Normalize(NormalizationForm.FormD).Where(character => char.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark).ToArray());
        return string.Join(' ', plain.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// The one with that name as it is written or, when none has it, the only one that differs in accents or spaces.
    /// Null when several do: nobody guesses where the money goes.
    /// </summary>
    public static T? Find<T>(IEnumerable<T> named, Func<T, string> nameOf, string? text) where T : class
    {
        var (key, name) = (Of(text), text?.Trim());
        var alike = named.Where(one => Of(nameOf(one)) == key).ToList();
        return alike.Find(one => string.Equals(nameOf(one).Trim(), name, StringComparison.OrdinalIgnoreCase)) ?? (alike.Count == 1 ? alike[0] : null);
    }
}
