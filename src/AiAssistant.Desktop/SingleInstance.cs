using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AiAssistant.Application.Diagnostics;

namespace AiAssistant.Desktop;

/// <summary>
/// Single-instance activation: a Unix domain socket on macOS/Linux and a named pipe on Windows.
/// Closing the window only hides it (capture keeps running), so launching the app again must bring
/// the existing window back instead of starting a second recorder. The Windows pipe covers the
/// unpackaged desktop app without requiring a service or a second process.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string ShowMessage = "show";
    private const string ShowReportsMessage = "show-reports";
    private const byte MessageTerminator = (byte)'\n';

    private readonly string _socketPath;
    private readonly Lock _sync = new();
    private Socket? _listener;
    private NamedPipeServerStream? _pipeListener;
    private Semaphore? _instanceGate;
    private bool _ownsGate;
    private CancellationTokenSource? _shutdown;
    private bool _disposed;

    public SingleInstance(string socketPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        _socketPath = GetEffectiveSocketPath(socketPath);
    }

    /// <summary>True when this instance owns the listener (socket or pipe).</summary>
    public bool IsActive
    {
        get
        {
            lock (_sync)
            {
                return _listener is not null || _pipeListener is not null;
            }
        }
    }

    /// <summary>Returns true when an already-running instance accepted the activation request.</summary>
    public static bool TryActivateExisting(string socketPath) => TryActivateExisting(socketPath, showReports: false);

    /// <summary>
    /// Asks the running instance to surface itself (optionally on the reports page). The payload is
    /// a fixed token, never user input, so a local process cannot inject a command.
    /// </summary>
    public static bool TryActivateExisting(string socketPath, bool showReports)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        var effectivePath = GetEffectiveSocketPath(socketPath);
        var message = showReports ? ShowReportsMessage : ShowMessage;
        if (OperatingSystem.IsWindows())
        {
            // The semaphore is a fast existence check; the pipe carries the activation request.
            // If the pipe is temporarily unavailable, the existing instance still owns capture and
            // a second recorder must not start.
            if (HasRunningInstance(effectivePath))
            {
                _ = TryActivatePipe(effectivePath, message);
                return true;
            }

            return false;
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        if (!File.Exists(effectivePath))
        {
            return false;
        }

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(effectivePath));
            var payload = Encoding.UTF8.GetBytes(message + "\n");
            var sent = 0;
            while (sent < payload.Length)
            {
                var chunk = socket.Send(payload.AsSpan(sent));
                if (chunk <= 0)
                {
                    break;
                }

                sent += chunk;
            }

            // Signal the end of the request before disposing. On macOS, closing a Unix socket
            // immediately after a partial send dropped the unread remainder of the message.
            try
            {
                socket.Shutdown(SocketShutdown.Send);
            }
            catch (SocketException ex)
            {
                // The request is already queued; a missing half-close must not start a second app.
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Desktop.SingleInstance.TryActivateExisting.Shutdown",
                    ex);
            }

            // Wait briefly for the server's acknowledgement so this process does not dispose the
            // socket before the peer has read the token. Older servers simply time out.
            try
            {
                socket.ReceiveTimeout = 1000;
                var acknowledgement = new byte[8];
                _ = socket.Receive(acknowledgement);
            }
            catch (SocketException ex)
            {
                SuppressedExceptionLog.Trace(
                    "Desktop.SingleInstance.TryActivateExisting.Ack",
                    ex);
            }

            return sent == payload.Length;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ArgumentException)
        {
            // Stale socket file from a crashed instance: the caller will start normally.
            return false;
        }
    }

    /// <summary>Starts listening; <paramref name="onActivate"/> runs on a background thread.</summary>
    public void Start(Action onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        Start(_ => onActivate());
    }

    /// <summary>Starts listening and receives the fixed activation token (show / show-reports).</summary>
    public void Start(Action<string> onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        if (OperatingSystem.IsWindows())
        {
            StartPipe(onActivate);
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
                if (File.Exists(_socketPath))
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

    private static bool TryActivatePipe(string socketPath, string message)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                GetPipeName(socketPath),
                PipeDirection.Out,
                PipeOptions.Asynchronous);
            client.Connect(timeout: 1000);
            client.Write(Encoding.UTF8.GetBytes(message + "\n"));
            client.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool HasRunningInstance(string socketPath)
    {
        try
        {
            using var gate = new Semaphore(1, 1, GetGateName(socketPath));
            if (gate.WaitOne(0))
            {
                gate.Release();
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    private void StartPipe(Action<string> onActivate)
    {
        NamedPipeServerStream listener;
        lock (_sync)
        {
            if (_disposed || _pipeListener is not null)
            {
                return;
            }

            Semaphore? gate = null;
            try
            {
                gate = new Semaphore(1, 1, GetGateName(_socketPath));
                if (!gate.WaitOne(0))
                {
                    gate.Dispose();
                    return;
                }

                listener = CreatePipe();
                _instanceGate = gate;
                _ownsGate = true;
                _pipeListener = listener;
                _shutdown = new CancellationTokenSource();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or WaitHandleCannotBeOpenedException)
            {
                if (gate is not null)
                {
                    if (_ownsGate)
                    {
                        gate.Release();
                        _ownsGate = false;
                    }

                    gate.Dispose();
                }

                _instanceGate = null;
                _pipeListener = null;
                return;
            }
        }

        _ = AcceptPipeLoopAsync(listener, onActivate, _shutdown!.Token);
    }

    private NamedPipeServerStream CreatePipe() =>
        new(
            GetPipeName(_socketPath),
            PipeDirection.In,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

    private static string DecodeMessage(ReadOnlySpan<byte> payload)
    {
        var text = Encoding.UTF8.GetString(payload).Trim();
        return string.Equals(text, ShowReportsMessage, StringComparison.Ordinal) ? ShowReportsMessage : ShowMessage;
    }

    private static string GetPipeName(string socketPath) => "AiAssistant-" + GetPathDigest(socketPath);

    private static string GetGateName(string socketPath) => @"Local\AiAssistant-" + GetPathDigest(socketPath);

    private static string GetPathDigest(string socketPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(socketPath)));
        return Convert.ToHexString(hash)[..16];
    }

    /// <summary>
    /// Unix domain socket paths are limited to ~108 bytes (macOS is stricter than Linux). A deep
    /// data directory would otherwise make single-instance startup fail silently. Long paths map to
    /// a short per-data-directory socket under the temp directory; the hash keeps the identity.
    /// </summary>
    private static string GetEffectiveSocketPath(string socketPath)
    {
        var full = Path.GetFullPath(socketPath);
        if (OperatingSystem.IsWindows() ||
            Encoding.UTF8.GetByteCount(full) <= 100)
        {
            return full;
        }

        var digest = GetPathDigest(full)[..12];
        var directory = Path.Combine(Path.GetTempPath(), "AiAssistant-" + digest);
        if (Encoding.UTF8.GetByteCount(Path.Combine(directory, "instance.sock")) > 100)
        {
            directory = Path.Combine("/tmp", "AiAssistant-" + digest);
        }

        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace(
                    "Desktop.SingleInstance.SetUnixFileMode",
                    ex);
            }
        }

        return Path.Combine(directory, "instance.sock");
    }

    private async Task AcceptPipeLoopAsync(
        NamedPipeServerStream initial,
        Action<string> onActivate,
        CancellationToken ct)
    {
        var listener = initial;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await listener.WaitForConnectionAsync(ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                listener.Dispose();
                return;
            }

            var message = ShowMessage;
            try
            {
                // Read the activation token before closing: disposing immediately after accept
                // can break the client's pipe write before it returns. A pipe read can be
                // partial, so accumulate until the newline terminator.
                var buffer = new byte[32];
                var total = 0;
                while (total < buffer.Length)
                {
                    var read = await listener.ReadAsync(buffer.AsMemory(total), ct);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (buffer.AsSpan(0, total).Contains(MessageTerminator))
                    {
                        break;
                    }
                }

                message = DecodeMessage(buffer.AsSpan(0, total));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // A client may disconnect without sending; the connection itself is activation.
            }

            try
            {
                onActivate(message);
            }
            catch (Exception ex)
            {
                // Activation must never crash the capture loop.
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.SingleInstance.AcceptPipeLoopAsync", ex);
            }

            listener.Dispose();
            lock (_sync)
            {
                if (ReferenceEquals(_pipeListener, listener))
                {
                    _pipeListener = null;
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                listener = CreatePipe();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return;
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    listener.Dispose();
                    return;
                }

                _pipeListener = listener;
            }
        }
    }

    private async Task AcceptLoopAsync(Action<string> onActivate, CancellationToken ct)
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

            var message = ShowMessage;
            try
            {
                var buffer = new byte[32];
                var total = 0;
                client.ReceiveTimeout = 1000;
                while (total < buffer.Length)
                {
                    var read = client.Receive(buffer.AsSpan(total));
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                    if (buffer.AsSpan(0, total).Contains(MessageTerminator))
                    {
                        break;
                    }
                }

                message = DecodeMessage(buffer.AsSpan(0, total));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Connection itself is activation; a missing payload means "show".
            }

            try
            {
                // Uni-directional protocol ack: the client holds the socket until this arrives,
                // so closing it cannot truncate the activation token on macOS.
                client.Send(Encoding.UTF8.GetBytes("ok\n"));
            }
            catch (SocketException ex)
            {
                SuppressedExceptionLog.Trace("Desktop.SingleInstance.AcceptLoopAsync.Ack", ex);
            }

            client.Dispose();
            try
            {
                onActivate(message);
            }
            catch (Exception ex)
            {
                // Activation must never crash the capture loop.
                AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.SingleInstance.AcceptLoopAsync", ex);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _shutdown?.Cancel();
            _shutdown?.Dispose();
            _shutdown = null;
            _listener?.Dispose();
            _listener = null;
            _pipeListener?.Dispose();
            _pipeListener = null;
            if (_ownsGate)
            {
                _instanceGate?.Release();
                _ownsGate = false;
            }

            _instanceGate?.Dispose();
            _instanceGate = null;
        }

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
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.SingleInstance.Dispose", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            // 无权限删除 socket 文件属预期，忽略即可。
            AiAssistant.Application.Diagnostics.SuppressedExceptionLog.Trace("Desktop.SingleInstance.Dispose", ex);
        }
    }
}
