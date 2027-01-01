using System.Globalization;

namespace PersonalFinance.Modules.Integrations.Domain;

public static partial class ImportFileReader
{
    /// <summary>The CSV that Bluecoins exports: one line per movement, and two per transfer.</summary>
    private sealed class BluecoinsCsv
    {
        /// <summary>Both halves are rounded to cents in their own currency, so brought to the base one they may be cents apart.</summary>
        private const decimal HalfTolerance = 0.05m;

        /// <summary>Beyond this it is not money, and applying a rate to it could overflow.</summary>
        private const decimal TooMuch = 1_000_000_000_000_000m;

        private readonly List<List<string>> _table;
        private readonly int _type, _date, _title, _amount, _account, _currency, _group, _category, _notes, _labels, _rate;
        private readonly bool _dayFirst;
        private readonly string? _baseCurrency;

        /// <summary>The accounts in the base currency.</summary>
        private readonly HashSet<string> _inBase;

        private readonly List<ParsedRow> _rows = [];

        /// <summary>The lines of transfers whose other half has not appeared yet.</summary>
        private readonly Dictionary<(string Date, string Title), List<Half>> _halves = [];

        private sealed record Half(int Line, List<string> Cells, decimal Amount);

        public BluecoinsCsv(List<List<string>> table, Func<string[], int> column)
        {
            _table = table;
            _type = column(["type", "tipo"]);
            _date = column(["date", "fecha"]);
            _title = column(["title", "item or payee", "titulo", "nombre"]);
            _amount = column(["amount", "monto", "importe"]);
            _account = column(["account", "cuenta"]);
            _currency = column(["currency", "moneda"]);
            _group = column(["category group name", "parent category", "grupo de categoria", "tipo de categoria"]);
            _category = column(["category", "categoria"]);
            _notes = column(["notes", "notas"]);
            _labels = column(["labels", "label", "etiquetas"]);
            _rate = column(["exchange rate", "conversionrate", "conversion rate", "tipo de cambio"]);

            var lines = table.Skip(1).ToList();
            _dayFirst = DayFirst(lines.Select(cells => Cell(cells, _date)));
            _baseCurrency = MostCommon(lines.Where(cells => RateOf(cells) == 1).Select(CurrencyIn));
            _inBase = lines.GroupBy(AccountOf, StringComparer.OrdinalIgnoreCase)
                .Where(group => _baseCurrency is not null && MostCommon(group.Select(CurrencyIn)) == _baseCurrency)
                .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Whether the file has the columns that only Bluecoins writes together.</summary>
        public bool IsRecognized => _type >= 0 && _date >= 0 && _title >= 0 && _amount >= 0 && _account >= 0;

        public List<ParsedRow> ReadRows()
        {
            foreach (var (index, cells) in _table.Index().Skip(1))
            {
                ReadLine(index + 1, cells);
            }

            // Its other account may be hidden in Bluecoins, which leaves it out of the file.
            _rows.AddRange(_halves.Values.SelectMany(waiting => waiting).Select(alone =>
                Row(alone.Line, alone.Cells, ImportKind.Transfer, Math.Abs(alone.Amount), "Transferencia sin su otra mitad en el archivo.")));

            return _rows.OrderBy(row => row.Line).ToList();
        }

        private void ReadLine(int line, List<string> cells)
        {
            var amount = AmountOf(cells) ?? 0;
            if (KindOf(Cell(cells, _type)) is not { } kind)
            {
                _rows.Add(Row(line, cells, ImportKind.Expense, Math.Abs(amount), "Tipo de movimiento no reconocido."));
            }
            else if (amount == 0)
            {
                _rows.Add(Row(line, cells, kind, 0, "Monto vacío o en cero."));
            }
            else if (kind == ImportKind.Transfer)
            {
                ReadHalf(new Half(line, cells, amount));
            }
            else
            {
                _rows.Add(Row(line, cells, kind, kind == ImportKind.OpeningBalance ? amount : Math.Abs(amount), null));
            }
        }

        /// <summary>
        /// A transfer comes as two lines, one per account: what leaves is negative, what arrives positive. They are
        /// matched by what they say and not by their order: one line left alone would shift every pair after it.
        /// </summary>
        private void ReadHalf(Half half)
        {
            var key = (Cell(half.Cells, _date), Cell(half.Cells, _title));
            if (!_halves.TryGetValue(key, out var waiting))
            {
                _halves[key] = waiting = [];
            }

            var match = waiting.FindIndex(other => AreHalves(other, half));
            if (match < 0)
            {
                waiting.Add(half);
                return;
            }

            var first = waiting[match];
            waiting.RemoveAt(match);
            _rows.Add(first.Amount > 0 ? Transfer(first.Line, half, first) : Transfer(first.Line, first, half));
        }

        private ParsedRow Transfer(int line, Half leaving, Half arriving)
        {
            var (amountOut, amountIn) = (Math.Abs(leaving.Amount), Math.Abs(arriving.Amount));
            var to = AccountOf(arriving.Cells);
            string? error = null;
            if (to.Length == 0)
            {
                error = "Falta una de las dos cuentas de la transferencia.";
            }
            else if (string.Equals(AccountOf(leaving.Cells), to, StringComparison.OrdinalIgnoreCase))
            {
                error = "La transferencia sale y llega a la misma cuenta.";
            }

            return Row(line, leaving.Cells, ImportKind.Transfer, amountOut, error, to, amountIn == amountOut ? null : amountIn);
        }

        /// <summary>Opposite signs and the same money: in the base currency when the two lines are in different ones.</summary>
        private bool AreHalves(Half one, Half other)
        {
            if (one.Amount > 0 == other.Amount > 0)
            {
                return false;
            }

            var (amount, otherAmount) = (Math.Abs(one.Amount), Math.Abs(other.Amount));
            if (CurrencyOfAmount(one.Cells) == CurrencyOfAmount(other.Cells))
            {
                return amount == otherAmount;
            }

            // Without both rates there is nothing to compare: the date and the title are what matches them.
            return RateOfAmount(one.Cells) is not { } rate || RateOfAmount(other.Cells) is not { } otherRate
                || Math.Abs(amount / rate - otherAmount / otherRate) <= HalfTolerance;
        }

        private ParsedRow Row(int line, List<string> cells, ImportKind kind, decimal value, string? error, string? counterAccount = null, decimal? counterAmount = null)
        {
            var isTransaction = kind is ImportKind.Income or ImportKind.Expense;
            var day = ParseDate(Cell(cells, _date), _dayFirst);
            var untitled = kind == ImportKind.Transfer ? "Transferencia" : "Movimiento importado";
            return new ParsedRow(
                line, kind, day, value, counterAmount, CurrencyOfAmount(cells), Cut(Cell(cells, _title), 120) ?? untitled, Cut(NoteOf(cells), 500), AccountOf(cells),
                counterAccount, isTransaction ? Cell(cells, _group) : null, isTransaction ? Cell(cells, _category) : string.Empty, LabelsOf(Cell(cells, _labels)),
                error ?? MissingIn(cells, day));
        }

        private string? MissingIn(List<string> cells, DateOnly? day)
        {
            if (day is null)
            {
                return "Fecha no reconocida.";
            }

            return AccountOf(cells).Length == 0 ? "Falta la cuenta." : null;
        }

        private string AccountOf(List<string> cells) => Cell(cells, _account);

        private string? CurrencyIn(List<string> cells) => CurrencyOf(Cell(cells, _currency));

        /// <summary>How many units of the currency of the line make one of the base currency, whose lines say 1.</summary>
        private decimal? RateOf(List<string> cells) =>
            decimal.TryParse(Cell(cells, _rate).Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && value is >= 0.000001m and <= 1_000_000m ? value : null;

        /// <summary>Something paid in dollars from an account in soles took soles out of it: what the file says, at the rate it says.</summary>
        private bool IsConverted(List<string> cells) =>
            _inBase.Contains(AccountOf(cells)) && CurrencyIn(cells) is { } own && own != _baseCurrency && RateOf(cells) is not null;

        private decimal? AmountOf(List<string> cells)
        {
            if (ParseAmount(Cell(cells, _amount)) is not { } value || Math.Abs(value) >= TooMuch)
            {
                return null;
            }

            return IsConverted(cells) ? decimal.Round(value / RateOf(cells)!.Value, 2, MidpointRounding.AwayFromZero) : value;
        }

        /// <summary>The currency of <see cref="AmountOf"/>, which is not the one of the line when it was converted.</summary>
        private string? CurrencyOfAmount(List<string> cells) => IsConverted(cells) ? _baseCurrency : CurrencyIn(cells);

        private decimal? RateOfAmount(List<string> cells) => IsConverted(cells) ? 1 : RateOf(cells);

        private string NoteOf(List<string> cells) => IsConverted(cells)
            ? $"{CurrencyIn(cells)} {Math.Abs(ParseAmount(Cell(cells, _amount)) ?? 0).ToString("0.00", CultureInfo.InvariantCulture)}. {Cell(cells, _notes)}"
            : Cell(cells, _notes);

        private static string? MostCommon(IEnumerable<string?> codes) =>
            codes.OfType<string>().GroupBy(code => code).OrderByDescending(group => group.Count()).Select(group => group.Key).FirstOrDefault();

        private static ImportKind? KindOf(string type) => TextKey.Of(type) switch
        {
            "e" or "expense" or "gasto" or "gastos" => ImportKind.Expense,
            "i" or "income" or "ingreso" or "ingresos" => ImportKind.Income,
            "t" or "transfer" or "transferencia" or "transferir" => ImportKind.Transfer,
            "n" or "new account" or "nueva cuenta" or "cuenta nueva" or "balance inicial" => ImportKind.OpeningBalance,
            _ => null
        };

        private static List<string> LabelsOf(string labels) => labels
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(label => new string(label.Replace(' ', '-').Where(character => char.IsLetterOrDigit(character) || character is '-' or '_').ToArray()))
            .Where(label => label.Length is > 0 and <= 40)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();
    }
}
