using System.Globalization;
using Microsoft.Data.Sqlite;
using PersonalFinance.Infrastructure.Bluecoins;

namespace PersonalFinance.IntegrationTests.Support;

/// <summary>A movement as Bluecoins stores it. Everything here is invented.</summary>
/// <param name="Type">2 opening balance, 3 expense, 4 income, 5 transfer.</param>
/// <param name="Soles">In the base currency, with its sign.</param>
/// <param name="Pair">The other half of a transfer.</param>
public sealed record BluecoinsRow(long Id, int Type, decimal Soles, long Account = 1, string Day = "2026-10-05", long? Pair = null, long Category = 8, string Item = "Almuerzo", string Currency = "PEN", decimal Rate = 1)
{
    public bool Deleted { get; init; }

    public string? Label { get; init; }
}

/// <summary>Databases like the ones Bluecoins copies to the cloud, made while the test runs.</summary>
public static class BluecoinsCopy
{
    private const string Tables = """
        CREATE TABLE TRANSACTIONSTABLE (transactionsTableID INTEGER PRIMARY KEY, itemID INTEGER, uidPairID INTEGER, amount INTEGER, transactionCurrency TEXT, conversionRateNew REAL,
            date TEXT, transactionTypeID INTEGER, categoryID INTEGER, accountID INTEGER, notes TEXT, deletedTransaction INTEGER, reminderTransaction INTEGER, newSplitTransactionID INTEGER);
        CREATE TABLE ACCOUNTSTABLE (accountsTableID INTEGER PRIMARY KEY, accountName TEXT, accountTypeID INTEGER, accountHidden INTEGER, accountCurrency TEXT, accountConversionRateNew REAL);
        CREATE TABLE ACCOUNTTYPETABLE (accountTypeTableID INTEGER PRIMARY KEY, accountTypeName TEXT);
        CREATE TABLE CHILDCATEGORYTABLE (categoryTableID INTEGER PRIMARY KEY, childCategoryName TEXT, parentCategoryID INTEGER);
        CREATE TABLE PARENTCATEGORYTABLE (parentCategoryTableID INTEGER PRIMARY KEY, parentCategoryName TEXT);
        CREATE TABLE ITEMTABLE (itemTableID INTEGER PRIMARY KEY, itemName TEXT);
        CREATE TABLE LABELSTABLE (labelsTableID INTEGER PRIMARY KEY, labelName TEXT, transactionIDLabels INTEGER);
        """;

    /// <summary>Accounts 1 (bank), 2 (savings) and 3 (dollars); categories 8 (food) and 9 (salary).</summary>
    private const string Catalogue = """
        INSERT INTO ACCOUNTTYPETABLE VALUES (4, 'Banco');
        INSERT INTO ACCOUNTSTABLE VALUES (1, 'Banco de prueba', 4, 0, 'PEN', 1.0), (2, 'Ahorro de prueba', 4, 0, 'PEN', 1.0), (3, 'Dólares de prueba', 4, 0, 'USD', 0.25);
        INSERT INTO PARENTCATEGORYTABLE VALUES (7, 'Grupo de prueba');
        INSERT INTO CHILDCATEGORYTABLE VALUES (8, 'Comida de prueba', 7), (9, 'Sueldo de prueba', 7);
        """;

    public static byte[] Of(params BluecoinsRow[] rows) => Make(Catalogue + string.Concat(rows.Select((row, index) => string.Create(
        CultureInfo.InvariantCulture,
        $"""
        INSERT INTO ITEMTABLE VALUES ({index + 100}, '{row.Item}');
        INSERT INTO TRANSACTIONSTABLE VALUES ({row.Id}, {index + 100}, {row.Pair ?? row.Id}, {(long)(row.Soles * 1_000_000)}, '{row.Currency}', {row.Rate}, '{row.Day} 13:00:00',
            {row.Type}, {(row.Type is 3 or 4 ? row.Category : 0)}, {row.Account}, NULL, {(row.Deleted ? 5 : 6)}, NULL, NULL);
        {(row.Label is null ? string.Empty : $"INSERT INTO LABELSTABLE (labelName, transactionIDLabels) VALUES ('{row.Label}', {row.Id});")}
        """))));

    /// <summary>What a copy has besides what is read from it, which is what matters to write in one.</summary>
    private const string Everything = """
        ALTER TABLE TRANSACTIONSTABLE ADD COLUMN accountPairID INTEGER;
        ALTER TABLE TRANSACTIONSTABLE ADD COLUMN status INTEGER;
        ALTER TABLE TRANSACTIONSTABLE ADD COLUMN accountReference INTEGER;
        ALTER TABLE TRANSACTIONSTABLE ADD COLUMN transferGroupID INTEGER;
        ALTER TABLE TRANSACTIONSTABLE ADD COLUMN creditCardInstallment INTEGER;
        ALTER TABLE ITEMTABLE ADD COLUMN itemAutoFillVisibility INTEGER;
        CREATE TABLE SETTINGSTABLE (settingsTableID INTEGER PRIMARY KEY, defaultSettings VARCHAR(255));
        INSERT INTO SETTINGSTABLE VALUES (1, 'PEN'), (7, '0');
        """;

    /// <summary>A whole copy, last changed in the phone at that millisecond.</summary>
    public static byte[] FromPhone(long lastChange, params BluecoinsRow[] rows) => Edit(Of(rows), lastChange, Everything);

    /// <summary>What a person does in the phone on top of the copy it has.</summary>
    public static byte[] Edit(byte[] copy, long lastChange, string sql, long version = SqliteBluecoinsBackups.KnownVersion) => With(
        copy, connection => Run(connection, $"{sql} UPDATE SETTINGSTABLE SET defaultSettings = '{lastChange}' WHERE settingsTableID = 7; PRAGMA user_version = {version};"));

    /// <summary>The rows of a query, with their values separated by bars.</summary>
    public static IReadOnlyList<string> Query(byte[] copy, string sql)
    {
        var rows = new List<string>();
        With(copy, connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? "-" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture))));
            }
        });
        return rows;
    }

    /// <summary>The file the app keeps next to the copy.</summary>
    public static byte[] Tracker(long lastChange, int count, long uploadedAt) => System.Text.Encoding.UTF8.GetBytes(
        $"[\n  {{\n    \"tracking_id\": \"{lastChange}\"\n  }},\n  {{\n    \"txn\": \"{count}\"\n  }},\n  {{\n    \"timestamp\": \"{uploadedAt}\"\n  }}\n]");

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static byte[] With(byte[] copy, Action<SqliteConnection> action)
    {
        var folder = Directory.CreateTempSubdirectory("bluecoins-test-");
        try
        {
            var path = Path.Combine(folder.FullName, "made.db");
            File.WriteAllBytes(path, copy);
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                action(connection);
            }

            return File.ReadAllBytes(path);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>A backup as the phone writes it: with a write-ahead log and the version of its format.</summary>
    public static byte[] Make(string sql, long version = SqliteBluecoinsBackups.KnownVersion)
    {
        var folder = Directory.CreateTempSubdirectory("bluecoins-test-");
        try
        {
            var path = Path.Combine(folder.FullName, "made.db");
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = $"PRAGMA journal_mode = WAL; {Tables} {sql} PRAGMA user_version = {version};";
                command.ExecuteNonQuery();
            }

            return File.ReadAllBytes(path);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
