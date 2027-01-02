using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.Infrastructure.Bluecoins;

/// <summary>
/// Adds rows to a copy of Bluecoins as its app writes them (ADR-026). It works on a file of its own, and before giving
/// it back compares every table with the one it started from: only what was added may be different.
/// </summary>
internal sealed class SqliteBluecoinsWriter : IBluecoinsWriter
{
    private const int ExpenseType = 3;
    private const int IncomeType = 4;
    private const int TransferType = 5;

    /// <summary>The category the app gives to every transfer, when the copy has none to look at.</summary>
    private const long TransferCategory = 3;

    private const decimal Micros = 1_000_000m;

    /// <summary>Where the header says whether the file goes with a write-ahead log: 2 when it does, 1 when it is complete by itself.</summary>
    private static readonly Range JournalMode = 18..20;

    private static readonly JsonSerializerOptions TrackerFormat = new() { WriteIndented = true, NewLine = "\n" };

    public Result<BluecoinsNewCopy> Add(byte[] copy, byte[] tracker, IReadOnlyList<BluecoinsAddition> additions)
    {
        if (!TryReadTracker(tracker, out var tracked))
        {
            return BluecoinsErrors.UnknownFormat;
        }

        var folder = Directory.CreateTempSubdirectory("bluecoins-");
        try
        {
            var (path, before) = (Path.Combine(folder.FullName, "copy.db"), Path.Combine(folder.FullName, "before.db"));
            var content = copy.ToArray();
            content.AsSpan(JournalMode).Fill(1);
            File.WriteAllBytes(path, content);
            File.WriteAllBytes(before, content);
            var written = Write(path, before, tracked, additions);
            if (written.IsFailure)
            {
                return written.Error;
            }

            content = File.ReadAllBytes(path);
            copy.AsSpan(JournalMode).CopyTo(content.AsSpan(JournalMode));
            var (change, count) = written.Value;
            return new BluecoinsNewCopy(content, MakeTracker(change, count, tracked.UploadedAt + 1), change);
        }
        catch (Exception exception) when (exception is SqliteException or InvalidCastException or OverflowException)
        {
            return BluecoinsErrors.UnknownFormat;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static Result<(long Change, long Count)> Write(string path, string before, Tracker tracked, IReadOnlyList<BluecoinsAddition> additions)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        SqliteBluecoinsBackups.Restrain(connection);
        Execute(connection, "PRAGMA trusted_schema = OFF; PRAGMA cell_size_check = ON; PRAGMA foreign_keys = OFF;");

        // Something that runs on its own when a row is added would change more than what was asked.
        if (Number(connection, "PRAGMA user_version") != SqliteBluecoinsBackups.KnownVersion || Number(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger'") != 0
            || Number(connection, $"SELECT CAST(defaultSettings AS INTEGER) FROM SETTINGSTABLE WHERE settingsTableID = {SqliteBluecoinsBackups.LastChangeSetting}") is not { } last
            || last <= 0)
        {
            return BluecoinsErrors.UnknownFormat;
        }

        var change = Math.Max(last, tracked.Change) + 1;
        using (var transaction = connection.BeginTransaction())
        {
            foreach (var addition in additions)
            {
                Insert(connection, addition);
            }

            Execute(
                connection, "UPDATE SETTINGSTABLE SET defaultSettings = $change WHERE settingsTableID = $setting",
                ("$change", change.ToString(CultureInfo.InvariantCulture)), ("$setting", SqliteBluecoinsBackups.LastChangeSetting));
            transaction.Commit();
        }

        if (!IsTheSamePlus(connection, before, additions))
        {
            return BluecoinsErrors.UnknownFormat;
        }

        return (change, Number(connection, "SELECT COUNT(*) FROM TRANSACTIONSTABLE WHERE reminderTransaction IS NULL") ?? 0);
    }

    private static void Insert(SqliteConnection connection, BluecoinsAddition addition)
    {
        var item = ItemOf(connection, addition.Description);
        var micros = (long)(addition.Amount * Micros);
        if (addition is { CounterId: { } counterId, CounterAccountId: { } counterAccountId })
        {
            var category = Number(connection, $"SELECT categoryID FROM TRANSACTIONSTABLE WHERE transactionTypeID = {TransferType} LIMIT 1") ?? TransferCategory;
            InsertRow(connection, addition, new Row(addition.Id, counterId, -micros, TransferType, category, addition.AccountId, counterAccountId, 1, addition.Id), item);
            InsertRow(connection, addition, new Row(counterId, addition.Id, micros, TransferType, category, counterAccountId, addition.AccountId, 2, addition.Id), item);
            return;
        }

        var isIncome = addition.Kind == ImportKind.Income;
        InsertRow(
            connection, addition,
            new Row(addition.Id, addition.Id, isIncome ? micros : -micros, isIncome ? IncomeType : ExpenseType, addition.CategoryId!.Value, addition.AccountId, addition.AccountId, 1, null), item);
        foreach (var label in addition.Labels)
        {
            Execute(connection, "INSERT INTO LABELSTABLE (labelName, transactionIDLabels) VALUES ($label, $id)", ("$label", label), ("$id", addition.Id));
        }
    }

    private static void InsertRow(SqliteConnection connection, BluecoinsAddition addition, Row row, long item) => Execute(
        connection,
        """
        INSERT INTO TRANSACTIONSTABLE (transactionsTableID, itemID, uidPairID, amount, transactionCurrency, conversionRateNew, date, transactionTypeID, categoryID, accountID, accountPairID,
            notes, status, accountReference, deletedTransaction, transferGroupID, creditCardInstallment)
        VALUES ($id, $item, $pair, $amount, $currency, 1.0, $date, $type, $category, $account, $accountPair, $notes, 0, $reference, 6, $group, 0)
        """,
        ("$id", row.Id), ("$item", item), ("$pair", row.PairId), ("$amount", row.Amount), ("$currency", addition.Currency),
        ("$date", addition.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)), ("$type", row.Type), ("$category", row.CategoryId), ("$account", row.AccountId),
        ("$accountPair", row.AccountPairId), ("$notes", addition.Note ?? string.Empty), ("$reference", row.Reference), ("$group", row.Group));

    /// <summary>The app keeps each name once.</summary>
    private static long ItemOf(SqliteConnection connection, string name)
    {
        var known = Number(connection, "SELECT itemTableID FROM ITEMTABLE WHERE itemName = $name ORDER BY itemTableID LIMIT 1", ("$name", name));
        if (known is not null)
        {
            return known.Value;
        }

        Execute(connection, "INSERT INTO ITEMTABLE (itemName, itemAutoFillVisibility) VALUES ($name, 0)", ("$name", name));
        return Number(connection, "SELECT last_insert_rowid()")!.Value;
    }

    /// <summary>Every row there was is still there as it was, and there are no more new movements than those asked for.</summary>
    private static bool IsTheSamePlus(SqliteConnection connection, string before, IReadOnlyList<BluecoinsAddition> additions)
    {
        Execute(connection, "ATTACH DATABASE $before AS before", ("$before", before));
        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM before.sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var isIntact = tables.TrueForAll(table =>
        {
            var name = table.Replace("\"", "\"\"", StringComparison.Ordinal);
            var except = table == "SETTINGSTABLE" ? $" WHERE settingsTableID <> {SqliteBluecoinsBackups.LastChangeSetting}" : string.Empty;
            return Number(connection, $"SELECT COUNT(*) FROM (SELECT rowid, * FROM before.\"{name}\"{except} EXCEPT SELECT rowid, * FROM main.\"{name}\")") == 0;
        });
        var added = Number(connection, "SELECT (SELECT COUNT(*) FROM main.TRANSACTIONSTABLE) - (SELECT COUNT(*) FROM before.TRANSACTIONSTABLE)");
        Execute(connection, "DETACH DATABASE before");
        return isIntact && added == additions.Sum(addition => addition.CounterId is null ? 1 : 2);
    }

    /// <summary>A list of three objects with one text each, in this order. Anything else is not known.</summary>
    private static bool TryReadTracker(byte[] content, out Tracker tracker)
    {
        tracker = default;
        try
        {
            if (JsonSerializer.Deserialize<List<Dictionary<string, string>>>(content) is not [{ Count: 1 } change, { Count: 1 } count, { Count: 1 } uploaded]
                || !long.TryParse(change.GetValueOrDefault("tracking_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var changedAt) || !count.ContainsKey("txn")
                || !long.TryParse(uploaded.GetValueOrDefault("timestamp"), NumberStyles.None, CultureInfo.InvariantCulture, out var uploadedAt))
            {
                return false;
            }

            tracker = new Tracker(changedAt, uploadedAt);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static byte[] MakeTracker(long change, long count, long uploadedAt) => JsonSerializer.SerializeToUtf8Bytes(
        new[] { ("tracking_id", change), ("txn", count), ("timestamp", uploadedAt) }
            .Select(field => new Dictionary<string, string> { [field.Item1] = field.Item2.ToString(CultureInfo.InvariantCulture) }),
        TrackerFormat);

    private static void Execute(SqliteConnection connection, string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = Command(connection, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static long? Number(SqliteConnection connection, string sql, params ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        using var command = Command(connection, sql, parameters);
        return command.ExecuteScalar() is long number ? number : null;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, ReadOnlySpan<(string Name, object? Value)> parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private readonly record struct Tracker(long Change, long UploadedAt);

    /// <param name="Reference">1 for the account a movement is of, 2 for the one a transfer arrives in.</param>
    /// <param name="Group">Shared by the halves of a transfer.</param>
    private sealed record Row(long Id, long PairId, long Amount, int Type, long CategoryId, long AccountId, long AccountPairId, int Reference, long? Group);
}
