using AiAssistant.Application.Diagnostics;
using AiAssistant.Core.Exceptions;

namespace AiAssistant.Application.IO;

/// <summary>What to do when the OS refuses to tighten a path's permissions.</summary>
public enum PermissionFailurePolicy
{
    /// <summary>Ignore the failure (callers that cannot act on it anyway).</summary>
    Ignore,

    /// <summary>Record a sanitized trace and report failure through the return value.</summary>
    Trace,

    /// <summary>Abort the operation: the path holds key material and must not stay world-readable.</summary>
    Throw,
}

/// <summary>
/// One implementation of "restrict this path to the current user" (0600 file / 0700 directory).
/// It used to be copy-pasted eight times with three different failure behaviours, so fixing one copy
/// did not fix the others — the silent-degradation bug in the backup path was a direct result.
/// </summary>
public static class UnixFilePermissions
{
    private const UnixFileMode OwnerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerDirectory = OwnerFile | UnixFileMode.UserExecute;

    /// <summary>Returns true when the path is restricted (or the platform has no POSIX modes).</summary>
    public static bool RestrictToOwner(
        string path,
        bool isDirectory = false,
        PermissionFailurePolicy policy = PermissionFailurePolicy.Trace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            File.SetUnixFileMode(path, isDirectory ? OwnerDirectory : OwnerFile);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            switch (policy)
            {
                case PermissionFailurePolicy.Throw:
                    throw new PlatformPermissionException(
                        $"Cannot restrict '{Path.GetFileName(path)}' to the current user.",
                        ex);
                case PermissionFailurePolicy.Trace:
                    SuppressedExceptionLog.Trace("Application.IO.UnixFilePermissions.RestrictToOwner", ex);
                    return false;
                default:
                    return false;
            }
        }
    }
}
