using Microsoft.Data.Sqlite;
using PersonalFinance.Infrastructure.Bluecoins;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.IntegrationTests;

/// <summary>Opening a Bluecoins backup, which is a file from outside. The databases are made here, with invented data.</summary>
public class BluecoinsBackupsTests
{
    private const string Schema = """
        CREATE TABLE TRANSACTIONSTABLE (transactionsTableID INTEGER PRIMARY KEY, itemID INTEGER, uidPairID INTEGER, amount INTEGER, transactionCurrency TEXT, conversionRateNew REAL,
            date TEXT, transactionTypeID INTEGER, categoryID INTEGER, accountID INTEGER, notes TEXT, deletedTransaction INTEGER, reminderTransaction INTEGER, newSplitTransactionID INTEGER);
        CREATE TABLE ACCOUNTSTABLE (accountsTableID INTEGER PRIMARY KEY, accountName TEXT, accountTypeID INTEGER, accountHidden INTEGER, accountCurrency TEXT, accountConversionRateNew REAL);
        CREATE TABLE ACCOUNTTYPETABLE (accountTypeTableID INTEGER PRIMARY KEY, accountTypeName TEXT);
        CREATE TABLE CHILDCATEGORYTABLE (categoryTableID INTEGER PRIMARY KEY, childCategoryName TEXT, parentCategoryID INTEGER);
        CREATE TABLE PARENTCATEGORYTABLE (parentCategoryTableID INTEGER PRIMARY KEY, parentCategoryName TEXT);
        CREATE TABLE ITEMTABLE (itemTableID INTEGER PRIMARY KEY, itemName TEXT);
        CREATE TABLE LABELSTABLE (labelsTableID INTEGER PRIMARY KEY, labelName TEXT, transactionIDLabels INTEGER);
        INSERT INTO ACCOUNTTYPETABLE VALUES (4, 'Banco');
        INSERT INTO ACCOUNTSTABLE VALUES (1, 'Banco de prueba', 4, 0, 'PEN', 1.0);
        INSERT INTO PARENTCATEGORYTABLE VALUES (7, 'Comida');
        INSERT INTO CHILDCATEGORYTABLE VALUES (8, 'Menú', 7);
        INSERT INTO ITEMTABLE VALUES (9, 'Almuerzo');
        INSERT INTO TRANSACTIONSTABLE VALUES (5000000000001, 9, 5000000000001, -12500000, 'PEN', 1.0, '2026-02-01 13:00:00', 3, 8, 1, NULL, 6, NULL, NULL);
        INSERT INTO LABELSTABLE VALUES (1, 'trabajo', 5000000000001);
        """;

    private static readonly SqliteBluecoinsBackups Backups = new();

    /// <summary>A backup as the phone writes it: with a write-ahead log and the version of its format.</summary>
    private static byte[] Backup(string sql = "", long version = SqliteBluecoinsBackups.KnownVersion, string schema = Schema)
    {
        var folder = Directory.CreateTempSubdirectory("bluecoins-test-");
        try
        {
            var path = Path.Combine(folder.FullName, "made.db");
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = $"PRAGMA journal_mode = WAL; {schema} {sql} PRAGMA user_version = {version};";
                command.ExecuteNonQuery();
            }

            return File.ReadAllBytes(path);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_backup_is_read_with_its_accounts_categories_and_labels()
    {
        var backup = Backups.Read(Backup()).Value;

        Assert.Equal(new BluecoinsAccount(1, "Banco de prueba", "Banco", "PEN", false, false), Assert.Single(backup.Accounts));
        Assert.Equal(new BluecoinsCategory(8, "Menú", "Comida"), Assert.Single(backup.Categories));
        var lunch = Assert.Single(backup.Movements);
        Assert.Equal((5000000000001L, ImportKind.Expense, 12.50m, new DateOnly(2026, 2, 1), "Almuerzo"), (lunch.Id, lunch.Kind, lunch.Amount, lunch.OccurredOn!.Value, lunch.Description));
        Assert.Equal(["trabajo"], lunch.Labels);
    }

    [Fact]
    public void What_is_not_a_backup_of_the_known_format_is_refused_and_leaves_nothing_behind()
    {
        static HashSet<string> Leftovers() => Directory.GetDirectories(Path.GetTempPath(), "bluecoins-*").Where(path => !path.Contains("bluecoins-test-", StringComparison.Ordinal)).ToHashSet();
        var before = Leftovers();

        var good = Backup(string.Join(' ', Enumerable.Range(20, 400).Select(id => $"INSERT INTO ITEMTABLE VALUES ({id}, 'Nombre de relleno {id}');")));
        var corrupt = good.ToArray();
        corrupt.AsSpan(4096, corrupt.Length - 8192).Fill(0xAB);

        Assert.Equal(BluecoinsErrors.NotABackup, Backups.Read([]).Error);
        Assert.Equal(BluecoinsErrors.NotABackup, Backups.Read("Tipo,Fecha,Monto"u8.ToArray()).Error);
        Assert.Equal(BluecoinsErrors.NotABackup, Backups.Read(corrupt).Error);
        Assert.Equal(BluecoinsErrors.NotABackup, Backups.Read(good[..(good.Length / 2)]).Error);
        Assert.Equal(BluecoinsErrors.NotABackup, Backups.Read(Backup("UPDATE TRANSACTIONSTABLE SET amount = 'mucho';")).Error);
        Assert.Equal(BluecoinsErrors.TooLarge, Backups.Read(new byte[SqliteBluecoinsBackups.MaxBytes + 1]).Error);

        // Another version, a table or a column that is gone, and a view in the place of a table.
        Assert.Equal(BluecoinsErrors.UnknownFormat, Backups.Read(Backup(version: 48)).Error);
        Assert.Equal(BluecoinsErrors.UnknownFormat, Backups.Read(Backup("DROP TABLE LABELSTABLE;")).Error);
        Assert.Equal(BluecoinsErrors.UnknownFormat, Backups.Read(Backup("ALTER TABLE TRANSACTIONSTABLE RENAME COLUMN amount TO amountNew;")).Error);
        Assert.Equal(BluecoinsErrors.UnknownFormat, Backups.Read(Backup("DROP TABLE ITEMTABLE; CREATE VIEW ITEMTABLE AS SELECT 1 AS itemTableID, 'x' AS itemName;")).Error);

        Assert.Empty(Leftovers().Except(before));
    }
}
