using System.Runtime.InteropServices;

namespace AiAssistant.Platform.Linux.PipeWire;

/// <summary>
/// Turns PipeWire format pods and spa_buffer memory into BGRA32 frames. Deliberately free of
/// native stream calls, listener registration, and waiter/slot management: those belong to
/// <see cref="PipeWireScreenCastStream"/>. Out parameters report the exact skip reason so the
/// caller can preserve its existing error-state and logging behaviour.
/// </summary>
internal sealed class PipeWireFrameProcessor
{
    /// <summary>单帧拷贝上限，避免畸形 chunk.Size 触发超大分配。</summary>
    private const long MaxFrameBytes = 512L * 1024 * 1024;

    private readonly TimeSpan _minFrameInterval;
    private DateTimeOffset _lastCopiedAt = DateTimeOffset.MinValue;

    public PipeWireFrameProcessor(TimeSpan minFrameInterval)
    {
        _minFrameInterval = minFrameInterval;
    }

    /// <summary>
    /// Parses a pw_param format pod. Returns false for a malformed pod (no error) or an
    /// unsupported format (<paramref name="error"/> set).
    /// </summary>
    public static bool TryParseNegotiatedFormat(
        IntPtr param,
        out int format,
        out int width,
        out int height,
        out string? error)
    {
        format = 0;
        width = 0;
        height = 0;
        error = null;

        var size = Marshal.ReadInt32(param);
        if (size <= 0 || size > 8192)
        {
            return false;
        }

        var bytes = new byte[8 + size];
        Marshal.Copy(param, bytes, 0, bytes.Length);
        if (!SpaPodCodec.TryParseVideoFormat(bytes, out format, out width, out height))
        {
            error = "unsupported negotiated video format";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads one spa_buffer and converts it to BGRA32. Returns false for rate limiting, empty or
    /// invalid buffers (no error), and unsupported pixel layouts (<paramref name="error"/> set).
    /// </summary>
    public bool TryCreateFrame(
        IntPtr bufferPointer,
        int negotiatedWidth,
        int negotiatedHeight,
        int negotiatedFormat,
        DateTimeOffset now,
        out PipeWireFrame? frame,
        out string? error)
    {
        frame = null;
        error = null;

        if (now - _lastCopiedAt < _minFrameInterval)
        {
            return false;
        }

        var spaBufferPointer = Marshal.ReadIntPtr(bufferPointer);
        if (spaBufferPointer == IntPtr.Zero)
        {
            return false;
        }

        var spaBuffer = Marshal.PtrToStructure<PipeWireNative.SpaBuffer>(spaBufferPointer);
        if (spaBuffer.DataCount == 0 || spaBuffer.Datas == IntPtr.Zero)
        {
            return false;
        }

        // spa_buffer.datas points at the first spa_data struct (not an array of pointers).
        var spaData = Marshal.PtrToStructure<PipeWireNative.SpaData>(spaBuffer.Datas);
        if (spaData.Data == IntPtr.Zero || spaData.Chunk == IntPtr.Zero)
        {
            return false;
        }

        var chunk = Marshal.PtrToStructure<PipeWireNative.SpaChunk>(spaData.Chunk);
        var width = negotiatedWidth;
        var height = negotiatedHeight;
        var format = negotiatedFormat;
        if (chunk.Size == 0 || width <= 0 || height <= 0 || format == 0)
        {
            return false;
        }

        // MaxSize 是整个映射区长度，chunk.Offset 是区内偏移；上界必须是 MaxSize - Offset，
        // 否则 chunk.Size > MaxSize 时尾部会越过映射区，Marshal.Copy 的 AV 无法捕获。
        if (chunk.Offset > int.MaxValue)
        {
            return false;
        }

        var offset = (int)chunk.Offset;
        var available = spaData.MaxSize == 0
            ? (long)chunk.Size
            : Math.Max(0L, (long)spaData.MaxSize - offset);
        var size = (int)Math.Min(Math.Min(chunk.Size, available), MaxFrameBytes);
        if (size <= 0)
        {
            return false;
        }

        var source = new byte[size];
        Marshal.Copy(IntPtr.Add(spaData.Data, offset), source, 0, size);
        if (!PipeWireFrameConverter.TryConvertToBgra32(source, width, height, chunk.Stride, format, out var bgra) ||
            bgra is null)
        {
            error = "unsupported pixel layout";
            return false;
        }

        frame = new PipeWireFrame(width, height, bgra, now);
        _lastCopiedAt = now;
        return true;
    }
}
