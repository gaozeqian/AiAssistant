using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using AiAssistant.Application.IO;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Exceptions;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage;
using AiAssistant.Storage.Backup;
using AiAssistant.Storage.KeyStores;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Manages database bootstrap migrations, integrity checks, portable encrypted backups and safe restores.
/// </summary>
public sealed class SqliteDatabaseMaintenanceService(EncryptedSqliteConnectionFactory connectionFactory) : IDatabaseMaintenanceService
{
    private const string StagingFolderName = "restore-pending";
    private const string ReadyMarkerName = "READY";
    private const string KeystoreReadyMarkerName = "keystore.ready";
    private const string LegacyStagedRestoreFileName = "restore-pending.zip";
    private const string PayloadDatabaseEntry = "database/aiassistant.enc.db";

    /// <summary>Suffix of the directory that holds the pre-restore contents while a swap is in flight.</summary>
    private const string RestoreRollbackSuffix = ".restore-rollback";

    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        _ = await SchemaMigrator.MigrateAsync(conn, ct);
    }

    public async Task<DatabaseHealthReport> CheckHealthAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        var version = await SchemaMigrator.GetCurrentVersionAsync(conn, ct);

        string integrity;
        await using (var integrityCmd = conn.CreateCommand())
        {
            integrityCmd.CommandText = "PRAGMA integrity_check;";
            integrity = (await integrityCmd.ExecuteScalarAsync(ct))?.ToString() ?? "unknown";
        }

        if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageIntegrityException($"SQLite integrity_check failed: {integrity}");
        }

        long eventCount;
        await using (var evCmd = conn.CreateCommand())
        {
            evCmd.CommandText = "SELECT count(*) FROM events;";
            eventCount = Convert.ToInt64(await evCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        long blobCount;
        await using (var blobCmd = conn.CreateCommand())
        {
            blobCmd.CommandText = "SELECT count(*) FROM content_refs;";
            blobCount = Convert.ToInt64(await blobCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        return new DatabaseHealthReport(
            IsHealthy: true,
            SchemaVersion: version,
            CipherDescription: "SQLite3MC (AES-256 / ChaCha20-Poly1305)",
            VectorBackend: connectionFactory.VectorBackendDiagnostic,
            EventCount: eventCount,
            EncryptedBlobCount: blobCount,
            IntegrityMessage: integrity);
    }

    public string CreateBackupKey() => BackupKeyCodec.CreateKey();

    /// <summary>
    /// The online backup and ZIP compression are synchronous and can take seconds on a large data
    /// directory; running them on the caller's thread would freeze the desktop UI. The whole core is
    /// therefore dispatched to the thread pool.
    /// </summary>
    public Task BackupEncryptedAsync(string destinationPath, string backupKey, CancellationToken ct) =>
        Task.Run(() => BackupEncryptedCoreAsync(destinationPath, backupKey, ct), ct);

    private async Task BackupEncryptedCoreAsync(string destinationPath, string backupKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupKey);
        var parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        // 不在这里删除已有备份：备份失败时旧备份是用户唯一的数据救命路径。
        // 新备份先写同目录临时文件，成功后原子替换。
        var tempDir = CreateTempDirectory("aiassistant-backup");
        try
        {
            var tempDb = Path.Combine(tempDir, "aiassistant.enc.db");
            await using (var sourceConn = await connectionFactory.OpenConnectionAsync(ct))
            await using (var destConn = await connectionFactory.OpenConnectionForPathAsync(tempDb, ct))
            {
                sourceConn.BackupDatabase(destConn);
                await destConn.CloseAsync();
            }

            RestrictToCurrentUser(tempDb, isDirectory: false);
            var masterKey = await connectionFactory.KeyStore.GetOrCreateMasterKeyAsync(
                connectionFactory.Options.MasterKeyId,
                ct);
            try
            {
                var payloadZip = Path.Combine(tempDir, "payload.zip");
                // 先建空文件并收紧权限，再写入：若等 ZipArchive 写完再 chmod，明文 master.key
                // 在整个压缩期间都会保持默认权限。
                File.WriteAllBytes(payloadZip, []);
                RestrictToCurrentUser(payloadZip, isDirectory: false);
                await using (var payloadStream = new FileStream(
                                 payloadZip,
                                 FileMode.Create,
                                 FileAccess.Write,
                                 FileShare.None))
                using (var zip = new ZipArchive(payloadStream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    zip.CreateEntryFromFile(tempDb, PayloadDatabaseEntry, CompressionLevel.Optimal);
                    AddDirectoryToZip(zip, connectionFactory.Options.MediaDirectory, "media");
                    var keyEntry = zip.CreateEntry("master.key", CompressionLevel.NoCompression);
                    await using var keyStream = keyEntry.Open();
                    await keyStream.WriteAsync(masterKey, ct);
                }

                RestrictToCurrentUser(payloadZip, isDirectory: false);
                var stagingPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await PortableBackupArchive.WriteAsync(stagingPath, backupKey, payloadZip, ct);
                    File.Move(stagingPath, destinationPath, overwrite: true);
                }
                catch
                {
                    TryDeleteFile(stagingPath);
                    throw;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    /// <summary>Immediate restore used by the CLI; the desktop uses stage/commit/apply instead.</summary>
    public Task RestoreEncryptedAsync(string backupSourcePath, string backupKey, CancellationToken ct) =>
        Task.Run(
            async () =>
            {
                await StageRestoreCoreAsync(backupSourcePath, backupKey, ct);
                if (!CommitStagedRestoreCore())
                {
                    throw new StorageIntegrityException("Failed to commit the staged restore.");
                }

                if (!await ApplyStagedRestoreCoreAsync(ct))
                {
                    throw new StorageIntegrityException("Failed to apply the staged restore.");
                }
            },
            ct);

    /// <summary>
    /// Validates the archive and prepares the staged database, media and a keystore re-wrapped for
    /// this machine. Nothing is applied until the caller commits the staging.
    /// </summary>
    public Task StageRestoreAsync(string backupSourcePath, string backupKey, CancellationToken ct) =>
        Task.Run(() => StageRestoreCoreAsync(backupSourcePath, backupKey, ct), ct);

    private async Task StageRestoreCoreAsync(string backupSourcePath, string backupKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupSourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupKey);
        var fullPath = Path.GetFullPath(backupSourcePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Encrypted backup file does not exist.", fullPath);
        }

        var tempDir = CreateTempDirectory("aiassistant-restore");
        try
        {
            var masterKey = await PortableBackupArchive.ExtractAsync(fullPath, backupKey, tempDir, ct);
            try
            {
                var extractedDb = Path.Combine(tempDir, PayloadDatabaseEntry);
                if (!File.Exists(extractedDb))
                {
                    throw new StorageIntegrityException("Backup payload does not contain the database.");
                }

                var tempFactory = new EncryptedSqliteConnectionFactory(
                    new StorageOptions { DataDirectory = tempDir },
                    new StaticKeyStore(masterKey));
                await VerifyRestorableAsync(tempFactory, extractedDb, ct);

                var stagingDir = StagingDirectory;
                if (Directory.Exists(stagingDir))
                {
                    Directory.Delete(stagingDir, recursive: true);
                }

                Directory.CreateDirectory(stagingDir);
                var stagedDb = Path.Combine(stagingDir, PayloadDatabaseEntry);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedDb)!);
                File.Copy(extractedDb, stagedDb, overwrite: true);
                CopyDirectoryIfPresent(Path.Combine(tempDir, "media"), Path.Combine(stagingDir, "media"));

                // Bind the backup's master key to this machine's OS keystore. The staged keystore is
                // swapped in together with the database, so the next start needs no backup key.
                var stagingKeyStore = connectionFactory.KeyStore.CreateForDirectory(stagingDir);
                await stagingKeyStore.ImportMasterKeyAsync(
                    connectionFactory.Options.MasterKeyId,
                    masterKey,
                    ct);

                // A key store may not use a directory at all (the in-memory test store does not), so
                // record that the key was re-wrapped instead of inferring it from the directory.
                File.WriteAllText(Path.Combine(stagingDir, KeystoreReadyMarkerName), "1");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(masterKey);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    public Task<bool> CommitStagedRestoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(CommitStagedRestoreCore());
    }

    private bool CommitStagedRestoreCore()
    {
        var stagingDir = StagingDirectory;
        if (!File.Exists(Path.Combine(stagingDir, PayloadDatabaseEntry)) ||
            !File.Exists(Path.Combine(stagingDir, KeystoreReadyMarkerName)))
        {
            return false;
        }

        File.WriteAllText(Path.Combine(stagingDir, ReadyMarkerName), "ready");
        return true;
    }

    public Task<bool> ApplyStagedRestoreAsync(CancellationToken ct) =>
        Task.Run(() => ApplyStagedRestoreCoreAsync(ct), ct);

    private async Task<bool> ApplyStagedRestoreCoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Same-machine archives from 0.1.6 and earlier are no longer supported; drop a stale marker
        // so it cannot be mistaken for a portable restore.
        TryDeleteFile(LegacyStagedRestorePath);

        var stagingDir = StagingDirectory;
        if (!File.Exists(Path.Combine(stagingDir, ReadyMarkerName)))
        {
            TryDeleteDirectory(stagingDir);
            return false;
        }

        var stagedDb = Path.Combine(stagingDir, PayloadDatabaseEntry);
        var dbPath = connectionFactory.Options.DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

        // 覆盖前先留一份原库（含 WAL/SHM）用于回滚。旧 WAL 属于旧库，必须先移出再替换，
        // 否则 SQLite 会把旧日志重放到新库上；但只有在能回滚的前提下才允许删除它。
        var rollbackDir = await BackupCurrentDatabaseAsync(dbPath, ct);
        var incoming = $"{dbPath}.restore-incoming";
        var mediaDir = connectionFactory.Options.MediaDirectory;
        var keystoreDir = connectionFactory.Options.KeyStoreDirectory;
        string? mediaRollback = null;
        string? keystoreRollback = null;
        try
        {
            // 先把新库写到同目录临时文件，再用一次原子替换顶替：直接 Copy 到目标文件时，
            // 磁盘写满会在中途留下半截数据库，回滚也救不回原库内容。
            File.Copy(stagedDb, incoming, overwrite: true);
            DeleteDatabaseSidecars(dbPath);
            File.Move(incoming, dbPath, overwrite: true);

            // 媒体与密钥库随数据库一起换，且同样两阶段：先把现网目录整目录 rename 到 rollback，
            // 复制失败时能逐字节还原。旧实现先 Directory.Delete(recursive) 再复制，
            // 磁盘满或权限失败会让媒体不可逆丢失，而数据库已经指向新库。
            mediaRollback = SwapDirectoryContents(Path.Combine(stagingDir, "media"), mediaDir);
            var stagedKeystore = Path.Combine(stagingDir, "keystore");
            if (Directory.Exists(stagedKeystore))
            {
                keystoreRollback = SwapDirectoryContents(stagedKeystore, keystoreDir);
            }
        }
        catch
        {
            TryDeleteFile(incoming);
            RollbackDirectory(mediaDir, mediaRollback);
            RollbackDirectory(keystoreDir, keystoreRollback);
            RestoreCurrentDatabase(dbPath, rollbackDir);
            throw;
        }

        TryDeleteDirectory(mediaRollback);
        TryDeleteDirectory(keystoreRollback);
        TryDeleteDirectory(rollbackDir);
        TryDeleteDirectory(stagingDir);
        return true;
    }

    /// <summary>
    /// Replaces <paramref name="destinationDir"/> with the contents of <paramref name="sourceDir"/> in two
    /// phases: the live directory is renamed aside first, so a failure while copying can put the original
    /// back byte-for-byte. Returns the rollback directory (null when there was nothing to preserve).
    /// </summary>
    internal static string? SwapDirectoryContents(string? sourceDir, string destinationDir)
    {
        string? rollbackDir = null;
        if (Directory.Exists(destinationDir))
        {
            rollbackDir = destinationDir + RestoreRollbackSuffix;
            TryDeleteDirectory(rollbackDir);
            Directory.Move(destinationDir, rollbackDir);
        }

        try
        {
            CopyDirectoryIfPresent(sourceDir, destinationDir);
        }
        catch
        {
            // Leave the destination absent rather than half-populated; the caller restores the rollback.
            TryDeleteDirectory(destinationDir);
            throw;
        }

        return rollbackDir;
    }

    internal static void RollbackDirectory(string destinationDir, string? rollbackDir)
    {
        if (rollbackDir is null)
        {
            return;
        }

        TryDeleteDirectory(destinationDir);
        try
        {
            Directory.Move(rollbackDir, destinationDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The original contents stay in the rollback directory; report it instead of losing the path.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Storage.Sqlite.SqliteDatabaseMaintenanceService.RollbackDirectory",
                ex);
        }
    }

    public Task<bool> DiscardStagedRestoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var existed = Directory.Exists(StagingDirectory) || File.Exists(LegacyStagedRestorePath);
        TryDeleteDirectory(StagingDirectory);
        TryDeleteFile(LegacyStagedRestorePath);
        return Task.FromResult(existed);
    }

    private string StagingDirectory =>
        Path.Combine(connectionFactory.Options.DataDirectory, StagingFolderName);

    private string LegacyStagedRestorePath =>
        Path.Combine(connectionFactory.Options.DataDirectory, LegacyStagedRestoreFileName);

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        RestrictToCurrentUser(path, isDirectory: true);
        return path;
    }

    /// <summary>
    /// Tightens a backup/restore temporary path to the current user. This is a security control, not a
    /// nicety: the staging directory holds a plaintext master key inside <c>payload.zip</c> before it is
    /// encrypted. Failing open would leave it readable by other local users on a multi-user machine, so
    /// a failure aborts the operation instead of being swallowed.
    /// </summary>
    /// <summary>
    /// Tightens a backup/restore temporary path to the current user. This is a security control, not a
    /// nicety: the staging directory holds a plaintext master key inside <c>payload.zip</c> before it is
    /// encrypted. Failing open would leave it readable by other local users on a multi-user machine, so
    /// a failure aborts the operation instead of being swallowed.
    /// </summary>
    private static void RestrictToCurrentUser(string path, bool isDirectory) =>
        UnixFilePermissions.RestrictToOwner(path, isDirectory, PermissionFailurePolicy.Throw);

    private static void TryDeleteDirectory(string? path)
    {
        try
        {
            if (path is not null && Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Storage.Sqlite.SqliteDatabaseMaintenanceService.TryDeleteDirectory",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Storage.Sqlite.SqliteDatabaseMaintenanceService.TryDeleteDirectory",
                ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Storage.Sqlite.SqliteDatabaseMaintenanceService.TryDeleteFile",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Storage.Sqlite.SqliteDatabaseMaintenanceService.TryDeleteFile",
                ex);
        }
    }

    private static async Task VerifyRestorableAsync(
        EncryptedSqliteConnectionFactory factory,
        string databasePath,
        CancellationToken ct)
    {
        await using var verifyConn = await factory.OpenConnectionForPathAsync(databasePath, ct);
        await using (var cmd = verifyConn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA integrity_check;";
            var status = (await cmd.ExecuteScalarAsync(ct))?.ToString();
            if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new StorageIntegrityException($"Refusing to restore corrupted backup '{databasePath}': {status}");
            }
        }

        var backupVersion = await SchemaMigrator.GetCurrentVersionAsync(verifyConn, ct);
        if (backupVersion > SchemaVersion.Current)
        {
            throw new SchemaMigrationException(
                $"Backup schema version ({backupVersion.Number}) is newer than current application ({SchemaVersion.Current.Number}).");
        }
    }

    private static void DeleteDatabaseSidecars(string dbPath)
    {
        foreach (var sidecar in new[] { $"{dbPath}-wal", $"{dbPath}-shm" })
        {
            if (File.Exists(sidecar))
            {
                File.Delete(sidecar);
            }
        }
    }

    /// <summary>
    /// Copies the live database so a failed restore can be undone. The WAL is checkpointed first:
    /// copying the main file and the WAL as two independent operations can interleave with a write and
    /// yield "old database + new WAL", which SQLite may open as corrupt — exactly when the rollback is
    /// the only thing left. After a TRUNCATE checkpoint the main file is self-contained; the sidecars
    /// are still copied when present so a busy checkpoint degrades to the previous best-effort copy.
    /// </summary>
    private async Task<string?> BackupCurrentDatabaseAsync(string dbPath, CancellationToken ct)
    {
        if (!File.Exists(dbPath))
        {
            return null;
        }

        var rollbackDir = Path.Combine(connectionFactory.Options.DataDirectory, "restore-rollback");
        TryDeleteDirectory(rollbackDir);
        Directory.CreateDirectory(rollbackDir);

        try
        {
            await using var conn = await connectionFactory.OpenConnectionAsync(ct);
            await using var checkpoint = conn.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await checkpoint.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A busy or read-only store must not block the restore; fall back to copying the sidecars.
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                "Storage.Sqlite.SqliteDatabaseMaintenanceService.BackupCurrentDatabaseAsync",
                ex);
        }

        File.Copy(dbPath, Path.Combine(rollbackDir, Path.GetFileName(dbPath)), overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = $"{dbPath}{suffix}";
            if (File.Exists(sidecar))
            {
                File.Copy(sidecar, Path.Combine(rollbackDir, Path.GetFileName(sidecar)), overwrite: true);
            }
        }

        return rollbackDir;
    }

    /// <summary>Puts the pre-restore database back; only called when the staged copy failed midway.</summary>
    private static void RestoreCurrentDatabase(string dbPath, string? rollbackDir)
    {
        if (rollbackDir is null)
        {
            return;
        }

        var backupDb = Path.Combine(rollbackDir, Path.GetFileName(dbPath));
        if (!File.Exists(backupDb))
        {
            return;
        }

        File.Copy(backupDb, dbPath, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var backupSidecar = Path.Combine(rollbackDir, $"{Path.GetFileName(dbPath)}{suffix}");
            if (File.Exists(backupSidecar))
            {
                File.Copy(backupSidecar, $"{dbPath}{suffix}", overwrite: true);
            }
        }
    }

    private static void AddDirectoryToZip(ZipArchive zip, string directory, string prefix)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(directory, file).Replace(Path.DirectorySeparatorChar, '/');
            zip.CreateEntryFromFile(file, $"{prefix}/{relative}", CompressionLevel.Optimal);
        }
    }

    /// <summary>
    /// Copies <paramref name="sourceDir"/> into <paramref name="destinationDir"/>, creating an empty
    /// destination when the source is absent so a backup without media still yields a valid tree.
    /// </summary>
    private static void CopyDirectoryIfPresent(string? sourceDir, string destinationDir)
    {
        if (sourceDir is null || !Directory.Exists(sourceDir))
        {
            Directory.CreateDirectory(destinationDir);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationDir)!);
        CopyDirectory(sourceDir, destinationDir);
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectory(directory, Path.Combine(destinationDir, Path.GetFileName(directory)));
        }
    }
}
