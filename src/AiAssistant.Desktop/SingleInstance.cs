using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AiAssistant.Application.Diagnostics;

namespace AiAssistant.Desktop;

/// <summary>
/// Single-instance activation next to the encrypted store. Closing the window only hides it
/// (capture keeps running), so launching the app again must bring the existing window back instead
/// of starting a second recorder that opens the same database.
/// Unix uses a domain socket; Windows uses a named mutex (authority) plus a named pipe (activation).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string ActivationMessage = "show";

    /// <summary>Retry budget for a duplicate launch whose first instance is still initializing.</summary>
    private static readonly TimeSpan ActivationConnectTimeout = TimeSpan.FromSeconds(5);
    private const int ActivationConnectAttempts = 50;
    private const int ActivationConnectIntervalMs = 200;

    private readonly string _socketPath;
    private readonly string _windowsIdentity;

    /// <summary>Process-lifetime mutex handles; released by the OS when the process exits.</summary>
    private static readonly List<Mutex> PrimaryMutexes = [];

    /// <summary>
    /// Process-lifetime lock-file handles for POSIX. Kept open (and therefore locked) for as long as
    /// the process runs; the kernel releases the advisory lock when the process exits, so a crash
    /// never leaves a stale "another instance is running" marker behind.
    /// </summary>
    private static readonly List<FileStream> PrimaryLocks = [];

    private readonly Lock _sync = new();
    private Socket? _listener;
    private NamedPipeServerStream? _pipe;
    private CancellationTokenSource? _shutdown;
    private bool _disposed;

    public SingleInstance(string socketPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        _socketPath = socketPath;
        _windowsIdentity = CreateWindowsIdentity(socketPath);
    }

    private string PipeName => $"aiassistant-instance-{_windowsIdentity}";

    private static string MutexNameFor(string socketPath) =>
        $"Local\\AiAssistant.Instance.{CreateWindowsIdentity(socketPath)}";

    /// <summary>Sidecar lock file used as the POSIX authority for "this data directory is in use".</summary>
    private static string LockPathFor(string socketPath) =>
        Path.ChangeExtension(Path.GetFullPath(socketPath), ".lock");

    /// <summary>
    /// Claims the per-data-directory instance name before any runtime work starts. Returns false when
    /// another process already owns it, which is the only race-free way to detect a duplicate: the
    /// activation endpoint only exists after the first instance finishes shell initialization.
    /// Windows uses a named mutex; Linux/macOS use an exclusive lock on <c>instance.lock</c>, because
    /// an advisory file lock is the only POSIX primitive with the same atomic, crash-safe semantics.
    /// </summary>
    public static bool TryBecomePrimary(string socketPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);

        if (OperatingSystem.IsWindows())
        {
            // createdNew == false means another process owns this name. The handle is intentionally kept
            // for the process lifetime so later launches keep seeing the same instance.
            var mutex = new Mutex(initiallyOwned: false, MutexNameFor(socketPath), out var createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return false;
            }

            lock (PrimaryMutexes)
            {
                PrimaryMutexes.Add(mutex);
            }

            return true;
        }

        var lockPath = LockPathFor(socketPath);
        try
        {
            var directory = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // FileShare.None maps to flock(LOCK_EX|LOCK_NB) on Unix: a second opener fails immediately
            // instead of blocking, which is what a duplicate launch needs.
            var handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            lock (PrimaryLocks)
            {
                PrimaryLocks.Add(handle);
            }

            return true;
        }
        catch (IOException ex)
        {
            // Held by another process (or the file is on a filesystem without advisory locks).
            SuppressedExceptionLog.Trace("Desktop.SingleInstance.TryBecomePrimary", ex);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            // Cannot prove exclusivity, so refuse to start a second recorder against the same store.
            SuppressedExceptionLog.Trace("Desktop.SingleInstance.TryBecomePrimary", ex);
            return false;
        }
    }

    /// <summary>Returns true when an already-running instance accepted the activation request.</summary>
    public static bool TryActivateExisting(string socketPath) =>
        TryActivateExistingAsync(socketPath).GetAwaiter().GetResult();

    /// <summary>
    /// Retries for up to <see cref="ActivationConnectTimeout"/> because the first instance may still be
    /// initializing its shell and therefore not listening yet. A single connect attempt would treat
    /// that window as "not running" and start a second recorder.
    /// </summary>
    public static async Task<bool> TryActivateExistingAsync(string socketPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);

        if (OperatingSystem.IsWindows())
        {
            return TryActivateExistingWindows(socketPath);
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        var payload = Encoding.UTF8.GetBytes(ActivationMessage);
        var deadlineTicks = Environment.TickCount64 + (long)ActivationConnectTimeout.TotalMilliseconds;
        for (var attempt = 0; attempt < ActivationConnectAttempts && Environment.TickCount64 < deadlineTicks; attempt++)
        {
            if (TrySendActivation(socketPath, payload))
            {
                return true;
            }

            await Task.Delay(ActivationConnectIntervalMs, ct).ConfigureAwait(false);
        }

        return false;
    }

    private static bool TrySendActivation(string socketPath, byte[] payload)
    {
        if (!File.Exists(socketPath))
        {
            return false;
        }

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            socket.Send(payload);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ArgumentException)
        {
            // Stale socket file from a crashed instance, or the listener is not bound yet.
            return false;
        }
    }

    /// <summary>True when something is still listening on the socket path.</summary>
    private static bool IsSocketAlive(string socketPath)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Starts listening; <paramref name="onActivate"/> runs on a background thread.</summary>
    public void Start(Action onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        if (OperatingSystem.IsWindows())
        {
            StartWindows(onActivate);
            return;
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || _listener is not null)
            {
                return;
            }

            try
            {
                // A stale socket from a crashed instance must be removed before bind, but a live
                // instance's socket must not: deleting it would silently break activation for the
                // process that still owns it. Probe first, delete only when nothing answers.
                if (File.Exists(_socketPath) && !IsSocketAlive(_socketPath))
                {
                    File.Delete(_socketPath);
                }

                var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
                listener.Listen(4);
                _listener = listener;
                _shutdown = new CancellationTokenSource();
            }
            catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
            {
                _listener = null;
                return;
            }
        }

        _ = AcceptLoopAsync(onActivate, _shutdown!.Token);
    }

    public void Dispose()
    {
        Socket? listener;
        NamedPipeServerStream? pipe;
        CancellationTokenSource? shutdown;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            listener = _listener;
            pipe = _pipe;
            shutdown = _shutdown;
            _listener = null;
            _pipe = null;
            _shutdown = null;
        }

        // Cancel first so the accept loops observe shutdown, then unblock them by closing the handle.
        shutdown?.Cancel();
        shutdown?.Dispose();
        listener?.Dispose();
        pipe?.Dispose();

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            if (File.Exists(_socketPath))
            {
                File.Delete(_socketPath);
            }
        }
        catch (IOException ex)
        {
            // 清理遗留 socket 文件失败属预期，忽略即可。
            SuppressedExceptionLog.Trace("Desktop.SingleInstance.Dispose", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            // 无权限删除 socket 文件属预期，忽略即可。
            SuppressedExceptionLog.Trace("Desktop.SingleInstance.Dispose", ex);
        }
    }

    private async Task AcceptLoopAsync(Action onActivate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener!.AcceptAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            client.Dispose();
            try
            {
                onActivate();
            }
            catch (Exception ex)
            {
                // Activation must never crash the capture loop.
                SuppressedExceptionLog.Trace("Desktop.SingleInstance.AcceptLoopAsync", ex);
            }
        }
    }

    private static bool TryActivateExistingWindows(string socketPath)
    {
        var identity = CreateWindowsIdentity(socketPath);

        // The mutex — not the pipe — decides whether an instance exists: the pipe server is only
        // created once the shell finishes Avalonia initialization, so probing the pipe alone would
        // treat a first instance that is still starting up as "not running" and start a second
        // recorder against the same encrypted database.
        try
        {
            using var existing = Mutex.OpenExisting(MutexNameFor(socketPath));
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        var pipeName = $"aiassistant-instance-{identity}";
        var payload = Encoding.UTF8.GetBytes(ActivationMessage);
        // Monotonic clock: the retry budget must not depend on wall-clock jumps.
        var deadlineTicks = Environment.TickCount64 + (long)ActivationConnectTimeout.TotalMilliseconds;
        for (var attempt = 0; attempt < ActivationConnectAttempts && Environment.TickCount64 < deadlineTicks; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None);
                client.Connect(ActivationConnectIntervalMs);
                client.Write(payload, 0, payload.Length);
                client.Flush();
                return true;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                // The first instance has not opened its pipe yet, is rebuilding it, or its ACL denies
                // this caller. All three mean "keep retrying, never start a second recorder".
            }
        }

        // The instance exists but could not be asked to show its window; exiting is still correct,
        // because a second recorder would fight over the same database and microphone.
        SuppressedExceptionLog.Trace(
            "Desktop.SingleInstance.TryActivateExistingWindows",
            new TimeoutException("Running instance did not accept the activation request."));
        return true;
    }

    private void StartWindows(Action onActivate)
    {
        CancellationToken token;
        lock (_sync)
        {
            if (_disposed || _pipe is not null || _shutdown is not null)
            {
                return;
            }

            _shutdown = new CancellationTokenSource();
            token = _shutdown.Token;
        }

        _ = AcceptWindowsActivationAsync(onActivate, token);
    }

    private async Task AcceptWindowsActivationAsync(Action onActivate, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            lock (_sync)
            {
                if (_disposed || ct.IsCancellationRequested)
                {
                    return;
                }

                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                _pipe = server;
            }

            try
            {
                await server.WaitForConnectionAsync(ct);
                // Bound the read: a client that connects and never closes must not wedge the loop.
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(2));
                var buffer = new byte[16];
                _ = await server.ReadAsync(buffer, readCts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                // Shutdown, or the client disconnected before writing: rebuild the server below.
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_pipe, server))
                    {
                        _pipe = null;
                    }
                }

                server.Dispose();
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                onActivate();
            }
            catch (Exception ex)
            {
                // Activation must never crash the capture loop.
                SuppressedExceptionLog.Trace("Desktop.SingleInstance.AcceptWindowsActivationAsync", ex);
            }
        }
    }

    /// <summary>Stable per-data-directory identity; Windows paths are case-insensitive.</summary>
    private static string CreateWindowsIdentity(string socketPath)
    {
        var normalized = Path.GetFullPath(socketPath).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }
}
