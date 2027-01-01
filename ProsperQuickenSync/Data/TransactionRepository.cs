using Microsoft.Data.Sqlite;
using ProsperQuickenSync.Models;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ProsperQuickenSync.Data;

public sealed class TransactionRepository
{
    private const int CurrentSchemaVersion = 2;
    private readonly string _databasePath;
    private readonly DateTime _exportStartDate;
    private readonly string _quickenAccountName;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public TransactionRepository(string databasePath, DateTime exportStartDate, string quickenAccountName)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path required", nameof(databasePath));
        if (string.IsNullOrWhiteSpace(quickenAccountName)) throw new ArgumentException("Quicken account name required", nameof(quickenAccountName));
        _databasePath = Path.GetFullPath(databasePath);
        _exportStartDate = exportStartDate.Date;
        _quickenAccountName = quickenAccountName.Trim();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _databasePath, ForeignKeys = true }.ToString());
        connection.Open();
        using var busy = connection.CreateCommand();
        busy.CommandText = "PRAGMA busy_timeout = 10000;";
        busy.ExecuteNonQuery();
        return connection;
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        bool existing = File.Exists(_databasePath);
        using var connection = OpenConnection();
        CheckIntegrity(connection);
        int version = ReadVersion(connection);
        if (version > CurrentSchemaVersion)
            throw new InvalidOperationException($"Database schema {version} is newer than this application supports ({CurrentSchemaVersion}). No changes made.");

        bool hasTransactions = TableExists(connection, "Transactions");
        bool hasBatches = TableExists(connection, "ImportBatches");
        bool hasItems = TableExists(connection, "ImportBatchItems");
        bool hasSettings = TableExists(connection, "DatabaseSettings");

        // Version zero can mean a new database OR the legacy database from Stage 3.
        // Refuse unknown or incomplete schemas rather than trying a destructive repair.
        if (version == 0 && (hasTransactions || hasBatches || hasItems || hasSettings))
        {
            if (!(hasTransactions && hasBatches && hasItems))
                throw new InvalidOperationException("Unrecognized legacy database schema. Restore a known backup or migrate manually.");
            ValidateLegacyColumns(connection);
        }
        if (version == 1 && !(hasTransactions && hasBatches && hasItems))
            throw new InvalidOperationException("Schema version 1 is missing expected tables. No changes made.");
        if (version == 2 && !(hasTransactions && hasBatches && hasItems && hasSettings))
            throw new InvalidOperationException("Schema version 2 is missing expected tables. No changes made.");

        if (version < CurrentSchemaVersion)
        {
            if (existing && new FileInfo(_databasePath).Length > 0)
            {
                string backup = CreateBackup(connection);
                Console.WriteLine($"Pre-migration backup: {backup}");
            }
            using var migration = connection.BeginTransaction();
            try
            {
                if (version == 0)
                {
                    Execute(connection, migration, """
                        CREATE TABLE IF NOT EXISTS Transactions (
                            Id INTEGER PRIMARY KEY AUTOINCREMENT,
                            Fingerprint TEXT NOT NULL UNIQUE,
                            TransactionDate TEXT NOT NULL,
                            Description TEXT NOT NULL,
                            Amount TEXT NOT NULL,
                            OccurrenceNumber INTEGER NOT NULL,
                            FirstSeenUtc TEXT NOT NULL,
                            LastSeenUtc TEXT NOT NULL,
                            ImportStatus TEXT NOT NULL DEFAULT 'PendingImport',
                            ImportedUtc TEXT NULL
                        );
                        CREATE TABLE IF NOT EXISTS ImportBatches (
                            BatchId TEXT PRIMARY KEY,
                            CreatedUtc TEXT NOT NULL,
                            ConfirmedUtc TEXT NULL,
                            CancelledUtc TEXT NULL,
                            FilePath TEXT NOT NULL,
                            Status TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS ImportBatchItems (
                            BatchId TEXT NOT NULL,
                            TransactionId INTEGER NOT NULL,
                            PRIMARY KEY (BatchId, TransactionId),
                            FOREIGN KEY (BatchId) REFERENCES ImportBatches(BatchId),
                            FOREIGN KEY (TransactionId) REFERENCES Transactions(Id)
                        );
                        CREATE INDEX IF NOT EXISTS IX_Transactions_ImportStatus ON Transactions(ImportStatus);
                        CREATE INDEX IF NOT EXISTS IX_Transactions_TransactionDate ON Transactions(TransactionDate);
                        """);
                    Execute(connection, migration, "PRAGMA user_version = 1;");
                }
                if (version <= 1)
                {
                    Execute(connection, migration, """
                        CREATE TABLE IF NOT EXISTS DatabaseSettings (
                            SettingKey TEXT PRIMARY KEY,
                            SettingValue TEXT NOT NULL
                        );
                        """);
                    Execute(connection, migration, "PRAGMA user_version = 2;");
                }
                migration.Commit();
            }
            catch
            {
                migration.Rollback();
                throw;
            }
        }

        CheckIntegrity(connection);
        CheckForeignKeys(connection);
        ValidateLegacyColumns(connection);
        BindOrValidateConfiguration(connection);
        if (ReadVersion(connection) != CurrentSchemaVersion)
            throw new InvalidOperationException("Migration version verification failed.");
        Console.WriteLine($"SQLite schema v{CurrentSchemaVersion} verified; minimum date {_exportStartDate:MM/dd/yyyy}.");
    }

    private static int ReadVersion(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static bool TableExists(SqliteConnection connection, string name)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name;";
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static void ValidateLegacyColumns(SqliteConnection connection)
    {
        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["Transactions"] = new[] { "Id", "Fingerprint", "TransactionDate", "Description", "Amount", "OccurrenceNumber", "FirstSeenUtc", "LastSeenUtc", "ImportStatus", "ImportedUtc" },
            ["ImportBatches"] = new[] { "BatchId", "CreatedUtc", "ConfirmedUtc", "CancelledUtc", "FilePath", "Status" },
            ["ImportBatchItems"] = new[] { "BatchId", "TransactionId" }
        };
        foreach (var (table, required) in expected)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
            using var reader = cmd.ExecuteReader();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) columns.Add(reader.GetString(1));
            if (required.Any(column => !columns.Contains(column)))
                throw new InvalidOperationException($"Unexpected schema in {table}; migration halted without deleting data.");
        }
    }

    private static void CheckIntegrity(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        using var reader = cmd.ExecuteReader();
        var errors = new List<string>();
        while (reader.Read())
        {
            string result = reader.GetString(0);
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase)) errors.Add(result);
        }
        if (errors.Count > 0) throw new InvalidOperationException("SQLite integrity check failed: " + string.Join("; ", errors.Take(3)));
    }

    private static void CheckForeignKeys(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_key_check;";
        using var reader = cmd.ExecuteReader();
        if (reader.Read()) throw new InvalidOperationException("SQLite foreign-key check failed. Database left unchanged.");
    }

    private string CreateBackup(SqliteConnection source)
    {
        string directory = Path.Combine(Path.GetDirectoryName(_databasePath)!, "Backups");
        Directory.CreateDirectory(directory);
        string backup = Path.Combine(directory, $"ProsperTransactions_PreMigration_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.db");
        using var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup }.ToString());
        destination.Open();
        source.BackupDatabase(destination);
        CheckIntegrity(destination);
        return backup;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void BindOrValidateConfiguration(SqliteConnection connection)
    {
        string start = _exportStartDate.ToString("yyyy-MM-dd", Invariant);
        using var transaction = connection.BeginTransaction();
        try
        {
            foreach (var (key, value) in new[] { ("ExportStartDate", start), ("QuickenAccountName", _quickenAccountName) })
            {
                using var lookup = connection.CreateCommand();
                lookup.Transaction = transaction;
                lookup.CommandText = "SELECT SettingValue FROM DatabaseSettings WHERE SettingKey=$key;";
                lookup.Parameters.AddWithValue("$key", key);
                var stored = lookup.ExecuteScalar() as string;
                if (stored != null && !string.Equals(stored, value, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Configuration mismatch for {key}: database='{stored}', app='{value}'. No changes made. Use a new database or an explicit migration.");
                if (stored == null)
                {
                    using var insert = connection.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText = "INSERT INTO DatabaseSettings(SettingKey,SettingValue) VALUES($key,$value);";
                    insert.Parameters.AddWithValue("$key", key);
                    insert.Parameters.AddWithValue("$value", value);
                    insert.ExecuteNonQuery();
                }
            }
            transaction.Commit();
        }
        catch { transaction.Rollback(); throw; }
    }

    public DateTime? GetLatestTransactionDate()
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT MAX(TransactionDate) FROM Transactions WHERE TransactionDate >= $start;";
        cmd.Parameters.AddWithValue("$start", _exportStartDate.ToString("yyyy-MM-dd", Invariant));
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? null : DateTime.ParseExact(Convert.ToString(value)!, "yyyy-MM-dd", Invariant);
    }

    public int SaveTransactions(IReadOnlyList<ProsperTransaction> transactions)
    {
        using var connection = OpenConnection();
        using var tx = connection.BeginTransaction();
        int inserted = 0;
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        string now = DateTime.UtcNow.ToString("O", Invariant);
        foreach (var item in transactions)
        {
            if (item.Date.Date < _exportStartDate) continue;
            string key = BuildBaseKey(item);
            occurrences.TryGetValue(key, out int count);
            occurrences[key] = ++count;
            string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{key}|{count}")));
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Transactions(Fingerprint,TransactionDate,Description,Amount,OccurrenceNumber,FirstSeenUtc,LastSeenUtc,ImportStatus)
                VALUES($fingerprint,$date,$description,$amount,$occurrence,$now,$now,'PendingImport')
                ON CONFLICT(Fingerprint) DO UPDATE SET LastSeenUtc=excluded.LastSeenUtc;
                """;
            cmd.Parameters.AddWithValue("$fingerprint", fingerprint);
            cmd.Parameters.AddWithValue("$date", item.Date.ToString("yyyy-MM-dd", Invariant));
            cmd.Parameters.AddWithValue("$description", item.Description.Trim());
            cmd.Parameters.AddWithValue("$amount", item.Amount.ToString("0.00", Invariant));
            cmd.Parameters.AddWithValue("$occurrence", count);
            cmd.Parameters.AddWithValue("$now", now);
            using var check = connection.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(*) FROM Transactions WHERE Fingerprint=$fingerprint;";
            check.Parameters.AddWithValue("$fingerprint", fingerprint);
            bool existed = Convert.ToInt32(check.ExecuteScalar()) != 0;
            cmd.ExecuteNonQuery();
            if (!existed) inserted++;
        }
        tx.Commit();
        return inserted;
    }

    public ImportBatch? CreateImportBatch(string exportDirectory)
    {
        Directory.CreateDirectory(exportDirectory);
        using var connection = OpenConnection();
        using var tx = connection.BeginTransaction();
        var items = new List<(long Id, ProsperTransaction Transaction)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT Id,TransactionDate,Description,Amount FROM Transactions
                WHERE ImportStatus='PendingImport' AND TransactionDate >= $start
                ORDER BY TransactionDate,Description,Amount,OccurrenceNumber;
                """;
            cmd.Parameters.AddWithValue("$start", _exportStartDate.ToString("yyyy-MM-dd", Invariant));
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) items.Add((reader.GetInt64(0), new ProsperTransaction
            {
                Date = DateTime.ParseExact(reader.GetString(1), "yyyy-MM-dd", Invariant),
                Description = reader.GetString(2),
                Amount = decimal.Parse(reader.GetString(3), Invariant)
            }));
        }
        if (items.Count == 0) { tx.Rollback(); return null; }
        string batchId = DateTime.UtcNow.ToString("yyyyMMddHHmmss", Invariant) + "-" + Guid.NewGuid().ToString("N")[..8];
        string filePath = Path.Combine(exportDirectory, $"ProsperQuicken_{batchId}.csv");
        try
        {
            WriteQuickenCsv(items.Select(x => x.Transaction), filePath);
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO ImportBatches(BatchId,CreatedUtc,FilePath,Status) VALUES($id,$now,$file,'Exported');";
                cmd.Parameters.AddWithValue("$id", batchId);
                cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", Invariant));
                cmd.Parameters.AddWithValue("$file", filePath);
                cmd.ExecuteNonQuery();
            }
            foreach (var item in items)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO ImportBatchItems(BatchId,TransactionId) VALUES($batch,$id);
                    UPDATE Transactions SET ImportStatus='Exported' WHERE Id=$id AND ImportStatus='PendingImport';
                    """;
                cmd.Parameters.AddWithValue("$batch", batchId);
                cmd.Parameters.AddWithValue("$id", item.Id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch
        {
            tx.Rollback();
            if (File.Exists(filePath)) File.Delete(filePath);
            throw;
        }
        return new ImportBatch { BatchId = batchId, FilePath = filePath, TransactionCount = items.Count };
    }

    public int ConfirmImport(string batchId) => ChangeBatchStatus(batchId, "Imported");
    public int CancelExport(string batchId) => ChangeBatchStatus(batchId, "Cancelled");

    private int ChangeBatchStatus(string batchId, string target)
    {
        using var connection = OpenConnection();
        using var tx = connection.BeginTransaction();
        using (var check = connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT Status FROM ImportBatches WHERE BatchId=$id;";
            check.Parameters.AddWithValue("$id", batchId);
            if ((check.ExecuteScalar() as string) != "Exported")
                throw new InvalidOperationException("Batch not found or no longer Exported.");
        }
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = target == "Imported"
            ? """
                UPDATE Transactions SET ImportStatus='Imported', ImportedUtc=$now
                WHERE ImportStatus='Exported' AND TransactionDate >= $start
                AND Id IN (SELECT TransactionId FROM ImportBatchItems WHERE BatchId=$id);
                """
            : """
                UPDATE Transactions SET ImportStatus='PendingImport'
                WHERE ImportStatus='Exported'
                AND Id IN (SELECT TransactionId FROM ImportBatchItems WHERE BatchId=$id);
                """;
        cmd.Parameters.AddWithValue("$id", batchId);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", Invariant));
        cmd.Parameters.AddWithValue("$start", _exportStartDate.ToString("yyyy-MM-dd", Invariant));
        int updated = cmd.ExecuteNonQuery();
        using var batch = connection.CreateCommand();
        batch.Transaction = tx;
        batch.CommandText = target == "Imported"
            ? "UPDATE ImportBatches SET Status='Imported',ConfirmedUtc=$now WHERE BatchId=$id;"
            : "UPDATE ImportBatches SET Status='Cancelled',CancelledUtc=$now WHERE BatchId=$id;";
        batch.Parameters.AddWithValue("$id", batchId);
        batch.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", Invariant));
        batch.ExecuteNonQuery();
        tx.Commit();
        return updated;
    }

    public void PrintImportStatus()
    {
        using var connection = OpenConnection();
        Console.WriteLine($"SQLite Import Status (from {_exportStartDate:MM/dd/yyyy}):");
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT ImportStatus,COUNT(*) FROM Transactions WHERE TransactionDate >= $start GROUP BY ImportStatus ORDER BY ImportStatus;";
            cmd.Parameters.AddWithValue("$start", _exportStartDate.ToString("yyyy-MM-dd", Invariant));
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) Console.WriteLine($"{reader.GetString(0)}: {reader.GetInt64(1)}");
        }
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT BatchId,Status,FilePath FROM ImportBatches ORDER BY CreatedUtc DESC LIMIT 20;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) Console.WriteLine($"Batch: {reader.GetString(0)} | {reader.GetString(1)} | {reader.GetString(2)}");
        }
    }

    public int GetTotalTransactionCount() => CountByStatus(null);
    public int GetPendingTransactionCount() => CountByStatus("PendingImport");
    public int GetExportedTransactionCount() => CountByStatus("Exported");
    public int GetImportedTransactionCount() => CountByStatus("Imported");
    private int CountByStatus(string? status)
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Transactions WHERE TransactionDate >= $start AND ($status IS NULL OR ImportStatus=$status);";
        cmd.Parameters.AddWithValue("$start", _exportStartDate.ToString("yyyy-MM-dd", Invariant));
        cmd.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string BuildBaseKey(ProsperTransaction item) => string.Join("|",
        item.Date.ToString("yyyyMMdd", Invariant),
        item.Description.Trim().ToUpperInvariant(),
        item.Amount.ToString("0.00", Invariant));

    private void WriteQuickenCsv(IEnumerable<ProsperTransaction> transactions, string filePath)
    {
        static string Escape(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        using var writer = new StreamWriter(filePath, false, new UTF8Encoding(true));
        writer.WriteLine("Date,Payee,FI Payee,Amount,Debit/Credit,Category,Account,Tag,Memo,Chknum");
        foreach (var t in transactions)
        {
            if (t.Date.Date < _exportStartDate) continue;
            writer.WriteLine(string.Join(",", t.Date.ToString("MM/dd/yyyy", Invariant), Escape(t.Description),
                Escape(t.Description), t.Amount.ToString("0.00", Invariant), "", "", Escape(_quickenAccountName), "", "", ""));
        }
    }
}

public sealed class ImportBatch
{
    public string BatchId { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public int TransactionCount { get; set; }
}
