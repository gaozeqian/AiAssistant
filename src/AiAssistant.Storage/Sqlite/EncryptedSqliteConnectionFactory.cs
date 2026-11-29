using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Exceptions;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>
/// Initializes SQLite3 Multiple Ciphers (SQLite3MC) and opens encrypted connections with WAL, busy_timeout,
/// key verification, and optional sqlite-vec extension probing (ADR-0003, ADR-0004).
/// </summary>
public sealed class EncryptedSqliteConnectionFactory
{
    private static readonly Lazy<bool> ProviderInitialized = new(() =>
    {
        SQLitePCL.Batteries_V2.Init();
        return true;
    });

    private readonly StorageOptions _options;
    private readonly IKeyStore _keyStore;

    // 探测结果由首个打开连接的线程写入，随后被检索/诊断线程读取；volatile 保证可见性。
    private volatile bool _vecProbeCompleted;
    private volatile bool _isSqliteVecAvailable;
    private volatile string _vecBackendDiagnostic = "NotProbed";

    /// <summary>How long a media-directory scan is trusted before it is repeated.</summary>
    private const int MediaBytesCacheTtlMs = 2_000;

    /// <summary>
    /// 已经切到 WAL 的数据库文件。WAL 是写在文件头里的持久属性，不是连接级设置，因此除首次
    /// 之外不需要每条连接再执行一次（那条 PRAGMA 会取写锁并读页 1）。按路径记录，因为备份与
    /// 校验会打开各自独立的临时库。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _walInitialized = new(StringComparer.Ordinal);

    private long _mediaBytesAtScan;
    private long _acceptedSinceScan;
    private long _mediaBytesScannedAtTicks;

    public EncryptedSqliteConnectionFactory(StorageOptions options, IKeyStore keyStore)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(keyStore);
        _ = ProviderInitialized.Value;
        _options = options;
        _keyStore = keyStore;
    }

    public StorageOptions Options => _options;
    public IKeyStore KeyStore => _keyStore;
    public bool IsNativeSqliteVecLoaded => _isSqliteVecAvailable;
    public string VectorBackendDiagnostic => _vecBackendDiagnostic;

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default) =>
        await OpenConnectionForPathAsync(_options.DatabasePath, ct);

    public async Task<SqliteConnection> OpenConnectionForPathAsync(string databasePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        var parentDir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        // Detect corrupted non-SQLite header vs unencrypted SQLite file before opening
        var masterKey = await _keyStore.GetOrCreateMasterKeyAsync(_options.MasterKeyId, ct);
        var passphrase = Convert.ToHexStringLower(masterKey);
        CryptographicOperationsZero(masterKey);
        if (!IsHex(passphrase))
        {
            // PRAGMA key 不支持参数化，只能拼接；这里就地保证拼接内容是纯十六进制，
            // 而不是依赖"上游只会传 hex"这一隐式前提。
            throw new StorageAuthenticationException("Master key encoding is not hexadecimal; refusing to build a PRAGMA key.");
        }

        var normalizedPath = Path.GetFullPath(databasePath);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        };

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            await connection.OpenAsync(ct);

            // Configure SQLite3MC cipher & apply key before any schema access
            await ExecutePragmaAsync(connection, $"PRAGMA key = '{passphrase}';", ct);

            // busy_timeout 与 foreign_keys 是连接级设置，每条连接都必须重设；journal_mode 不是。
            // 合并成一条命令只是省往返，不改变语义。
            var needsWal = !_walInitialized.ContainsKey(normalizedPath);
            await ExecutePragmaAsync(
                connection,
                needsWal
                    ? "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL;"
                    : "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;",
                ct);

            // Force immediate page 1 decryption & verification; fails with SQLITE_NOTADB (26) if wrong key or corrupt header.
            // 这条检查不能省：密钥错误时在这里得到明确的 StorageAuthenticationException，而不是在后续
            // 某条业务查询上得到一个指向错误位置的消息。
            await using (var checkCmd = connection.CreateCommand())
            {
                checkCmd.CommandText = "SELECT count(*) FROM sqlite_schema;";
                _ = await checkCmd.ExecuteScalarAsync(ct);
            }

            if (needsWal)
            {
                _walInitialized.TryAdd(normalizedPath, 0);
            }

            TryLoadSqliteVecExtension(connection);

            return connection;
        }
        catch (Exception ex)
        {
            await connection.DisposeAsync();
            throw TranslateSqliteException(ex, databasePath);
        }
    }

    /// <summary>
    /// Rejects a media write that would push the encrypted media directory over the cap. Only media is
    /// measured: the database and keystore cannot be evicted, so including them would delete every blob
    /// and still reject writes once the database alone exceeded the cap.
    /// </summary>
    /// <remarks>
    /// The directory is not re-scanned on every write: that was O(files) per captured frame and became
    /// the capture hot path at a few thousand screenshots. The scan is cached for
    /// <see cref="MediaBytesCacheTtlMs"/> and writes accepted since the last scan are accumulated, so a
    /// burst cannot overshoot the cap by more than its own size.
    /// </remarks>
    public void EnsureQuotaAllowsWrite(long additionalBytes)
    {
        if (_options.MaxStorageQuotaBytes is not { } maxBytes)
        {
            return;
        }

        var usedBytes = MediaBytesInUse();
        if (usedBytes + additionalBytes > maxBytes)
        {
            throw new StorageCapacityException(
                $"Media storage limit exceeded ({usedBytes + additionalBytes} bytes > quota {maxBytes} bytes).");
        }

        Interlocked.Add(ref _acceptedSinceScan, additionalBytes);
    }

    /// <summary>Bytes currently occupied by encrypted media; zero when nothing has been written yet.</summary>
    public long MediaBytesInUse()
    {
        if (!Directory.Exists(_options.MediaDirectory))
        {
            return 0;
        }

        var now = Environment.TickCount64;
        var scannedAt = Interlocked.Read(ref _mediaBytesScannedAtTicks);
        if (scannedAt != 0 && now - scannedAt < MediaBytesCacheTtlMs)
        {
            return Interlocked.Read(ref _mediaBytesAtScan) + Interlocked.Read(ref _acceptedSinceScan);
        }

        var actual = CalculateDirectorySize(_options.MediaDirectory);
        Interlocked.Exchange(ref _mediaBytesAtScan, actual);
        Interlocked.Exchange(ref _acceptedSinceScan, 0);
        Interlocked.Exchange(ref _mediaBytesScannedAtTicks, now);
        return actual;
    }

    /// <summary>Forces the next <see cref="MediaBytesInUse"/> call to re-scan (after eviction).</summary>
    public void InvalidateMediaBytesCache() => Interlocked.Exchange(ref _mediaBytesScannedAtTicks, 0);

    public static Exception TranslateSqliteException(Exception ex, string path)
    {
        if (ex is AiAssistantDomainException)
        {
            return ex;
        }

        if (ex is SqliteException sqliteEx)
        {
            return sqliteEx.SqliteErrorCode switch
            {
                26 => new StorageAuthenticationException(
                    $"Cannot decrypt or authenticate SQLite3MC database '{Path.GetFileName(path)}' (SQLITE_NOTADB). Verify encryption key or check for header corruption.",
                    sqliteEx),
                11 => new StorageIntegrityException(
                    $"Encrypted SQLite database '{Path.GetFileName(path)}' failed integrity check (SQLITE_CORRUPT).",
                    sqliteEx),
                13 => new StorageCapacityException(
                    $"Disk or database is full while writing '{Path.GetFileName(path)}' (SQLITE_FULL).",
                    sqliteEx),
                8 or 14 => new PlatformPermissionException(
                    $"Insufficient file permissions to access '{Path.GetFileName(path)}' (SQLite code {sqliteEx.SqliteErrorCode}).",
                    sqliteEx),
                _ => sqliteEx
            };
        }

        if (ex is UnauthorizedAccessException uae)
        {
            return new PlatformPermissionException($"OS denied file access for '{Path.GetFileName(path)}'.", uae);
        }

        if (ex is IOException ioEx && IsDiskFullIoException(ioEx))
        {
            return new StorageCapacityException($"Disk full while writing '{Path.GetFileName(path)}'.", ioEx);
        }

        return ex;
    }

    private void TryLoadSqliteVecExtension(SqliteConnection connection)
    {
        try
        {
            var candidatePath = ResolveVec0ExtensionPath();
            if (candidatePath is null)
            {
                if (!_vecProbeCompleted)
                {
                    _vecProbeCompleted = true;
                    _isSqliteVecAvailable = false;
                    _vecBackendDiagnostic = "EncryptedSqliteSimdFallback (vec0 native binary not found in probing paths)";
                }

                return;
            }

            connection.EnableExtensions(true);
            connection.LoadExtension(candidatePath, "sqlite3_vec_init");

            // vec_version() 只是诊断字符串，没必要每条连接都查一次。首次探测成功（或此前失败、
            // 本次成功）时读一次即可，之后仅加载扩展。
            if (!_vecProbeCompleted || !_isSqliteVecAvailable)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT vec_version();";
                var version = cmd.ExecuteScalar()?.ToString() ?? "unknown";
                _vecBackendDiagnostic = $"sqlite-vec ({version}) + EncryptedSqliteMirror";
            }

            _vecProbeCompleted = true;
            _isSqliteVecAvailable = true;
        }
        catch (Exception ex)
        {
            if (!_vecProbeCompleted)
            {
                _vecProbeCompleted = true;
                _isSqliteVecAvailable = false;
                _vecBackendDiagnostic = $"EncryptedSqliteSimdFallback ({ex.GetType().Name}: {ex.Message})";
            }
        }
    }

    private static string? ResolveVec0ExtensionPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var fileName = OperatingSystem.IsWindows()
            ? "vec0.dll"
            : OperatingSystem.IsMacOS()
                ? "vec0.dylib"
                : "vec0.so";

        var rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
            Architecture.Arm64 when OperatingSystem.IsWindows() => "win-arm64",
            Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
            Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
            Architecture.X64 when OperatingSystem.IsMacOS() => "osx-x64",
            _ => "linux-x64"
        };

        string[] candidates =
        [
            Path.Combine(baseDir, fileName),
            Path.Combine(baseDir, "runtimes", rid, "native", fileName)
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task ExecutePragmaAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static long CalculateDirectorySize(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return 0L;
        }

        // Enumerate through DirectoryInfo: the FileInfo instances it yields already carry the size
        // from the directory scan, so reading Length does not issue one extra stat per file.
        long total = 0;
        foreach (var file in new DirectoryInfo(directoryPath).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try
            {
                total += file.Length;
            }
            catch (Exception ex)
            {
                // Ignore transient temp files being deleted concurrently
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Storage.Sqlite.EncryptedSqliteConnectionFactory.CalculateDirectorySize", ex);
            }
        }

        return total;
    }

    private static bool IsDiskFullIoException(IOException ex)
    {
        const int HrErrorHandleDiskFull = unchecked((int)0x80070027);
        const int HrErrorDiskFull = unchecked((int)0x80070070);
        return ex.HResult is HrErrorHandleDiskFull or HrErrorDiskFull;
    }

    private static bool IsHex(string value) =>
        value.Length > 0 && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void CryptographicOperationsZero(byte[] bytes) =>
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
}
