using AiAssistant.Application.Ports;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AiAssistant.Processing.Ocr;

/// <summary>
/// On-demand image OCR fallback for windows whose accessibility tree exposes no text.
/// Only used when the PP-OCRv4 det/rec models and key dictionary are installed locally.
/// </summary>
public sealed class RapidOcrTextRecognizer : IImageOcrRecognizer, IDisposable
{
    private const int MaxBoxesPerFrame = 64;

    /// <summary>关闭时等待在途推理的上限；超时则把 session 留给进程退出。</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    private readonly RapidOcrOptions _options;
    private readonly ILogger<RapidOcrTextRecognizer> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private InferenceSession? _detection;
    private InferenceSession? _recognition;
    private IReadOnlyList<string>? _dictionary;
    private string? _errorType;
    private bool _disposed;

    public RapidOcrTextRecognizer(RapidOcrOptions options, ILogger<RapidOcrTextRecognizer> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _logger = logger;
    }

    public CapabilityState Capability => _errorType is not null
        ? CapabilityState.Degraded(
            CapabilityKind.Ocr,
            $"RapidOCR degraded ({_errorType})",
            "OCR 识别异常；请确认模型资产完整后点击「重新检查」。")
        : _options.HasAssets
            ? CapabilityState.Supported(CapabilityKind.Ocr, $"RapidOCR PP-OCRv4 ({_options.ModelVersion})")
            : CapabilityState.Degraded(
                CapabilityKind.Ocr,
                "OCR 模型资产未安装",
                "请安装 OCR 模型资产（检测/识别 ONNX 与字典文件）后点击「重新检查」。");

    /// <summary>Returns recognized text or null when OCR is unavailable or finds nothing.</summary>
    public async Task<string?> RecognizeAsync(ImageFrameBuffer frame, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_options.HasAssets || !RapidOcrImage.TryCreate(frame, out var image) || image is null)
        {
            return null;
        }

        await _gate.WaitAsync(ct);
        try
        {
            var text = await Task.Run(() => RecognizeCore(image, ct), ct);
            _errorType = null;
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _errorType = ex.GetType().Name;
            _logger.LogWarning("RapidOCR skipped an image after {ExceptionType}.", ex.GetType().Name);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // 采集侧超时后会放弃等待，但 OCR 仍可能在 InferenceSession.Run 里。先取得 gate
        // 独占再释放 session；取不到就保留，避免在推理中途释放原生句柄。
        if (!_gate.Wait(ShutdownGrace))
        {
            _logger.LogWarning(
                "RapidOCR dispose timed out after {Seconds}s waiting for an in-flight inference; leaving the sessions to process exit.",
                ShutdownGrace.TotalSeconds);
            return;
        }

        try
        {
            _detection?.Dispose();
            _recognition?.Dispose();
            _detection = null;
            _recognition = null;
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private string RecognizeCore(RapidOcrImage image, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var detection = GetDetectionSession();
        var (tensor, width, height, scaleX, scaleY) = image.ToDetectionTensor(_options.MaxSideLength);
        IReadOnlyList<RapidOcrBox> boxes;
        using (var input = new OnnxInput(NamedOnnxValue.CreateFromTensor(
                   detection.InputMetadata.Keys.First(),
                   new DenseTensor<float>(tensor, [1, 3, height, width]))))
        using (var results = detection.Run([input.Value]))
        {
            var output = results[0].AsTensor<float>();
            var dimensions = output.Dimensions;
            var mapHeight = dimensions[^2];
            var mapWidth = dimensions[^1];
            var probabilityMap = ReadOutputValues(output, mapWidth * mapHeight);
            boxes = RapidOcrDetPostProcessor.DetectBoxes(
                probabilityMap,
                mapWidth,
                mapHeight,
                _options.PixelThreshold,
                _options.BoxThreshold,
                scaleX,
                scaleY,
                image.Width,
                image.Height,
                _options.UnclipRatio);
            // The span is a byref into the tensor's storage; keep the owner reachable until decoding ends.
            GC.KeepAlive(output);
        }

        if (boxes.Count == 0)
        {
            return string.Empty;
        }

        var dictionary = GetDictionary();
        var recognition = GetRecognitionSession();
        var lines = new List<string>();
        foreach (var box in boxes.Take(MaxBoxesPerFrame))
        {
            ct.ThrowIfCancellationRequested();
            var (recognitionTensor, recognitionWidth) = image.ToRecognitionTensor(
                box,
                _options.RecHeight,
                _options.RecMaxWidth);
            using var recognitionInput = new OnnxInput(NamedOnnxValue.CreateFromTensor(
                recognition.InputMetadata.Keys.First(),
                new DenseTensor<float>(recognitionTensor, [1, 3, _options.RecHeight, recognitionWidth])));

            using var recognitionResults = recognition.Run([recognitionInput.Value]);
            var logits = recognitionResults[0].AsTensor<float>();
            var dimensions = logits.Dimensions;
            if (dimensions.Length < 3)
            {
                continue;
            }

            var (text, _) = RapidOcrCtcDecoder.GreedyDecode(
                ReadOutputValues(logits, dimensions[^2] * dimensions[^1]),
                dimensions[^2],
                dimensions[^1],
                dictionary);
            GC.KeepAlive(logits);
            if (!string.IsNullOrWhiteSpace(text))
            {
                lines.Add(text.Trim());
            }
        }

        var joined = string.Join('\n', lines);
        return joined.Length <= _options.MaxTextLength ? joined : joined[.._options.MaxTextLength];
    }

    private InferenceSession GetDetectionSession() => _detection ??= CreateSession(_options.DetModelPath);

    private InferenceSession GetRecognitionSession() => _recognition ??= CreateSession(_options.RecModelPath);

    /// <summary>
    /// Reads the first <paramref name="requiredLength"/> output values without copying. ORT returns a
    /// dense tensor whose <c>Buffer</c> is the storage itself; <c>ToArray()</c> used to duplicate the
    /// whole detection map (~2 MB per 1080p frame) and every recognition logits block per text box.
    /// The span stays valid because the owning result set is disposed only after decoding.
    /// </summary>
    private static ReadOnlySpan<float> ReadOutputValues(Tensor<float> tensor, int requiredLength)
    {
        if (requiredLength <= 0)
        {
            return ReadOnlySpan<float>.Empty;
        }

        if (tensor is DenseTensor<float> dense && dense.Buffer.Length >= requiredLength)
        {
            return dense.Buffer.Span[..requiredLength];
        }

        // Non-dense or unexpectedly small output: fall back to a copy and let the decoders apply
        // their own length validation.
        var copy = tensor.ToArray();
        return copy.Length >= requiredLength ? copy.AsSpan(0, requiredLength) : copy;
    }

    private IReadOnlyList<string> GetDictionary()
    {
        if (_dictionary is not null)
        {
            return _dictionary;
        }

        _dictionary = File.ReadAllLines(_options.KeysPath);
        return _dictionary;
    }

    private InferenceSession CreateSession(string modelPath)
    {
        var sessionOptions = new SessionOptions
        {
            IntraOpNumThreads = _options.Threads,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        return new InferenceSession(modelPath, sessionOptions);
    }

    /// <summary>
    /// Disposal scope for an inference input. <see cref="NamedOnnxValue"/> itself is not declared
    /// IDisposable, but the instance produced by <c>CreateFromTensor</c> owns a native OrtValue;
    /// without this lease it survives until the finalizer runs, far too late for per-frame OCR.
    /// </summary>
    private readonly struct OnnxInput(NamedOnnxValue value) : IDisposable
    {
        public NamedOnnxValue Value { get; } = value;

        public void Dispose() => (Value as IDisposable)?.Dispose();
    }
}
