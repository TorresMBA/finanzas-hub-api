using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;
using SQLitePCL;

namespace PersonalFinance.Infrastructure.Bluecoins;

/// <summary>
/// Opens a backup of Bluecoins, which is a SQLite database (ADR-025). It is a file from outside: it is copied to a
/// folder of its own that is always deleted, opened read only, and nothing is read until its format is the known one.
/// </summary>
internal sealed class SqliteBluecoinsBackups : IBluecoinsBackups
{
    /// <summary>The version of the format that was studied. Another one may mean the same columns hold something else.</summary>
    public const long KnownVersion = 47;

    public const int MaxBytes = BluecoinsBackup.MaxBytes;
    public const int MaxRows = 200_000;

    /// <summary>The row of the settings that says when something was last changed.</summary>
    public const int LastChangeSetting = 7;

    private const int CommandTimeoutSeconds = 30;
    private const int MaxValueBytes = 100_000;
    private const int InstructionsPerCheck = 100_000;

    /// <summary>A real copy is read in under a second.</summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(20);

    private static readonly Dictionary<string, string[]> RequiredColumns = new(StringComparer.Ordinal)
    {
        ["TRANSACTIONSTABLE"] =
        [
            "transactionsTableID", "itemID", "uidPairID", "amount", "transactionCurrency", "conversionRateNew", "date", "transactionTypeID", "categoryID", "accountID", "notes",
            "deletedTransaction", "reminderTransaction", "newSplitTransactionID"
        ],
        ["ACCOUNTSTABLE"] = ["accountsTableID", "accountName", "accountTypeID", "accountHidden", "accountCurrency", "accountConversionRateNew"],
        ["ACCOUNTTYPETABLE"] = ["accountTypeTableID", "accountTypeName"],
        ["CHILDCATEGORYTABLE"] = ["categoryTableID", "childCategoryName", "parentCategoryID"],
        ["PARENTCATEGORYTABLE"] = ["parentCategoryTableID", "parentCategoryName"],
        ["ITEMTABLE"] = ["itemTableID", "itemName"],
        ["LABELSTABLE"] = ["labelName", "transactionIDLabels"]
    };

    public Result<BluecoinsBackup> Read(byte[] content)
    {
        if (content.Length > MaxBytes)
        {
            return BluecoinsErrors.TooLarge;
        }

        if (!content.AsSpan().StartsWith("SQLite format 3\0"u8))
        {
            return BluecoinsErrors.NotABackup;
        }

        var folder = Directory.CreateTempSubdirectory("bluecoins-");
        try
        {
            var path = Path.Combine(folder.FullName, "backup.db");
            File.WriteAllBytes(path, content);

            // Immutable: SQLite neither locks it nor leaves files next to it, although the backup asks for a write-ahead log.
            var source = new SqliteConnectionStringBuilder { DataSource = $"{new Uri(path).AbsoluteUri}?immutable=1", Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            using var connection = new SqliteConnection(source.ToString()) { DefaultTimeout = CommandTimeoutSeconds };
            connection.Open();
            Restrain(connection);
            return Read(connection);
        }
        catch (Exception exception) when (exception is SqliteException or InvalidCastException or FormatException or OverflowException)
        {
            return BluecoinsErrors.NotABackup;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A file may bring columns, checks and views that are calculated when they are read, and the timeout of a command
    /// does not stop SQLite inside one. No value is longer than a note needs, and nothing takes longer than this.
    /// </summary>
    internal static void Restrain(SqliteConnection connection)
    {
        raw.sqlite3_limit(connection.Handle!, raw.SQLITE_LIMIT_LENGTH, MaxValueBytes);
        var started = Stopwatch.GetTimestamp();
        raw.sqlite3_progress_handler(connection.Handle!, InstructionsPerCheck, _ => Stopwatch.GetElapsedTime(started) > TimeLimit ? 1 : 0, null);
    }

    private static Result<BluecoinsBackup> Read(SqliteConnection connection)
    {
        // Nothing the file brings in its schema is allowed to run anything.
        using (var untrusted = connection.CreateCommand())
        {
            untrusted.CommandText = "PRAGMA trusted_schema = OFF; PRAGMA cell_size_check = ON;";
            untrusted.ExecuteNonQuery();
        }

        if (Query(connection, "PRAGMA quick_check(1)", row => row.GetString(0)) is not ["ok"])
        {
            return BluecoinsErrors.NotABackup;
        }

        if (Query(connection, "PRAGMA user_version", row => Required(row, 0)) is not [KnownVersion] || !HasRequiredColumns(connection))
        {
            return BluecoinsErrors.UnknownFormat;
        }

        var types = Query(connection, "SELECT accountTypeTableID, accountTypeName FROM ACCOUNTTYPETABLE", row => (Id: Required(row, 0), Name: Text(row, 1)));
        var accounts = Query(
            connection, "SELECT accountsTableID, accountName, accountTypeID, accountCurrency, accountConversionRateNew, accountHidden FROM ACCOUNTSTABLE",
            row => new BluecoinsAccountRow(
                Required(row, 0), Text(row, 1), Required(row, 2), types.FirstOrDefault(type => type.Id == Required(row, 2)).Name, Text(row, 3), Rate(row, 4),
                Whole(row, 5) is not (null or 0)));
        var categories = Query(
            connection,
            """
            SELECT child.categoryTableID, child.childCategoryName, (SELECT parentCategoryName FROM PARENTCATEGORYTABLE WHERE parentCategoryTableID = child.parentCategoryID LIMIT 1)
            FROM CHILDCATEGORYTABLE child
            """,
            row => new BluecoinsCategory(Required(row, 0), Text(row, 1) ?? string.Empty, Text(row, 2) ?? string.Empty));
        var items = Query(connection, "SELECT itemTableID, itemName FROM ITEMTABLE", row => (Id: Required(row, 0), Name: Text(row, 1) ?? string.Empty));
        var labels = Query(
            connection, "SELECT transactionIDLabels, labelName FROM LABELSTABLE WHERE transactionIDLabels IS NOT NULL", row => (Id: Required(row, 0), Name: Text(row, 1)?.Trim() ?? string.Empty));
        var transactions = Query(
            connection,
            """
            SELECT transactionsTableID, itemID, uidPairID, amount, transactionCurrency, conversionRateNew, date, transactionTypeID, categoryID, accountID, notes,
                   deletedTransaction, reminderTransaction, newSplitTransactionID
            FROM TRANSACTIONSTABLE ORDER BY date, transactionsTableID
            """,
            row => new BluecoinsTransactionRow(
                Required(row, 0), Whole(row, 1) ?? 0, Whole(row, 2) ?? 0, Required(row, 3), Text(row, 4), Rate(row, 5), Text(row, 6), Required(row, 7), Whole(row, 8) ?? 0,
                Required(row, 9), Text(row, 10), Whole(row, 11) ?? 0, Whole(row, 12), Whole(row, 13)));
        if (new[] { types.Count, accounts.Count, categories.Count, items.Count, labels.Count, transactions.Count }.Max() > MaxRows)
        {
            return BluecoinsErrors.TooLarge;
        }

        return BluecoinsBackup.From(new BluecoinsTables(
            accounts, categories, transactions, items.GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.First().Name),
            labels.Where(label => label.Name.Length > 0).Distinct().ToLookup(label => label.Id, label => label.Name))
        {
            LastChange = LastChange(connection)
        });
    }

    /// <summary>The setting the app keeps it in. Without it a copy can still be read, but not written.</summary>
    private static long? LastChange(SqliteConnection connection)
    {
        if (Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'SETTINGSTABLE'", row => row.GetString(0)).Count == 0)
        {
            return null;
        }

        var found = Query(connection, $"SELECT defaultSettings FROM SETTINGSTABLE WHERE settingsTableID = {LastChangeSetting}", row => row.GetValue(0).ToString());
        return found is [{ } text] && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var change) ? change : null;
    }

    /// <summary>Whether the tables are there, as tables, with the columns that are read. A new column of a later version does not matter.</summary>
    private static bool HasRequiredColumns(SqliteConnection connection)
    {
        var tables = Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND sql NOT LIKE 'CREATE VIRTUAL%'", row => row.GetString(0)).ToHashSet(StringComparer.Ordinal);
        return RequiredColumns.All(required =>
            tables.Contains(required.Key)
            && required.Value.Except(Query(connection, $"PRAGMA table_info({required.Key})", row => row.GetString(1)), StringComparer.Ordinal).FirstOrDefault() is null);
    }

    /// <summary>One row more than the most accepted, so that too many is told apart from just enough.</summary>
    private static List<T> Query<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> read)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (rows.Count <= MaxRows && reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    // SQLite lets any column hold any type and turns a text asked for as a number into 0. An amount read like that
    // would be wrong without anyone knowing, so a value of another type makes the whole backup unreadable.
    private static string? Text(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : (string)row.GetValue(column);

    private static long? Whole(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : (long)row.GetValue(column);

    private static long Required(SqliteDataReader row, int column) => (long)row.GetValue(column);

    /// <summary>SQLite only has floating point for a rate; it becomes a decimal here, before touching any amount.</summary>
    private static decimal Rate(SqliteDataReader row, int column) => row.GetValue(column) switch
    {
        double number => (decimal)number,
        long number => number,
        DBNull => 0,
        _ => throw new InvalidCastException("A number was expected.")
    };
}
