namespace AiAssistant.Core.Configuration;

/// <summary>
/// Every environment variable the product reads, in one place (R9).
/// Code must reference these constants instead of string literals so the audit can prove
/// the variable set is closed and matches docs/reference/environment-variables.md.
/// </summary>
/// <remarks>
/// Three variables are security boundaries and must never gain a UI control, log line or
/// diagnostics-export field: <see cref="DataDirectory"/>, <see cref="IpcToken"/> and
/// <see cref="TestSecretPrefix"/>. See the review red lines in CONTRIBUTING.md.
/// </remarks>
public static class EnvironmentNames
{
    // 数据与路径
    public const string ArtifactsRoot = "AIASSISTANT_ARTIFACTS_ROOT";

    /// <summary>Moving this at runtime orphans the encrypted database and its key store; no UI entry.</summary>
    public const string DataDirectory = "AIASSISTANT_DATA_DIRECTORY";
    public const string CaptureDirectories = "AIASSISTANT_CAPTURE_DIRECTORIES";
    public const string ModelsConfig = "AIASSISTANT_MODELS_CONFIG";
    public const string SherpaModelDir = "AIASSISTANT_SHERPA_MODEL_DIR";
    public const string WhisperModelPath = "AIASSISTANT_WHISPER_MODEL_PATH";
    public const string RapidOcrModelDir = "AIASSISTANT_RAPIDOCR_MODEL_DIR";
    public const string MacHelperPath = "AIASSISTANT_MAC_HELPER_PATH";
    public const string PdfFontPath = "AIASSISTANT_PDF_FONT_PATH";

    /// <summary>Inter-process authentication token; never surface it in UI, logs or exports.</summary>
    public const string IpcToken = "AIASSISTANT_IPC_TOKEN";

    // 采集节奏（P1-4）
    public const string CaptureAccessibilityFirst = "AIASSISTANT_CAPTURE_ACCESSIBILITY_FIRST";
    public const string CaptureIdleSeconds = "AIASSISTANT_CAPTURE_IDLE_SECONDS";
    public const string CaptureMaxFrameSeconds = "AIASSISTANT_CAPTURE_MAX_FRAME_SECONDS";

    // 浏览器标签页采集（P1-5）
    public const string BrowserTabIngest = "AIASSISTANT_BROWSER_TAB_INGEST";

    // 会议转录（P1-5）
    public const string MeetingTranscription = "AIASSISTANT_MEETING_TRANSCRIPTION";

    // 备份
    public const string BackupKey = "AIASSISTANT_BACKUP_KEY";

    // 模型网关
    public const string ModelBaseUrl = "AIASSISTANT_MODEL_BASE_URL";
    public const string ChatModel = "AIASSISTANT_CHAT_MODEL";
    public const string EmbeddingModel = "AIASSISTANT_EMBEDDING_MODEL";
    public const string EmbeddingQueryPrefix = "AIASSISTANT_EMBEDDING_QUERY_PREFIX";
    public const string SearchTopK = "AIASSISTANT_SEARCH_TOP_K";
    public const string EmbeddingDocumentStyle = "AIASSISTANT_EMBEDDING_DOCUMENT_STYLE";
    public const string ModelThink = "AIASSISTANT_MODEL_THINK";
    public const string ModelThinkingLevel = "AIASSISTANT_MODEL_THINKING_LEVEL";
    public const string ModelApiKey = "AIASSISTANT_MODEL_API_KEY";
    public const string ModelAllowRemote = "AIASSISTANT_MODEL_ALLOW_REMOTE";

    /// <summary>
    /// Per-process consent for non-interactive runs (CLI, unattended jobs) that cannot click the
    /// desktop consent card. Never persisted; the desktop revoke command still wins for the session.
    /// </summary>
    public const string PublicCloudConsent = "AIASSISTANT_PUBLIC_CLOUD_CONSENT";

    // 语音
    public const string AsrEngine = "AIASSISTANT_ASR_ENGINE";
    public const string KwsScore = "AIASSISTANT_KWS_SCORE";
    public const string KwsThreshold = "AIASSISTANT_KWS_THRESHOLD";
    /// <summary>Positive alias for the wake chime; prefer this over the negated legacy name.</summary>
    public const string VoiceWakeChime = "AIASSISTANT_VOICE_WAKE_CHIME";

    /// <summary>Deprecated: negated form kept for compatibility; read only when <see cref="VoiceWakeChime"/> is unset.</summary>
    public const string VoiceDisableChime = "AIASSISTANT_VOICE_DISABLE_CHIME";

    public const string VoiceRecordCommandAudio = "AIASSISTANT_VOICE_RECORD_COMMAND_AUDIO";

    /// <summary>
    /// Deprecated: retention is owned by <c>retention.json</c> and the desktop 「保留与清理」 card.
    /// The variable is still honoured as a first-launch seed but is scheduled for removal.
    /// </summary>
    public const string VoiceAudioRetentionDays = "AIASSISTANT_VOICE_AUDIO_RETENTION_DAYS";

    // 报告
    public const string ReportTime = "AIASSISTANT_REPORT_TIME";
    public const string ReportDisableSchedule = "AIASSISTANT_REPORT_DISABLE_SCHEDULE";

    // 保留与容量
    public const string MediaRetentionDays = "AIASSISTANT_MEDIA_RETENTION_DAYS";
    public const string MaxStorageGigabytes = "AIASSISTANT_MAX_STORAGE_GB";

    // 本地 MCP
    /// <summary>Explicit value pins the listener on/off at every start; the UI switch turns read-only.</summary>
    public const string McpEnabled = "AIASSISTANT_MCP_ENABLED";

    /// <summary>First-launch seed only: a port saved from the diagnostics page wins.</summary>
    public const string McpPort = "AIASSISTANT_MCP_PORT";

    public const string McpRpm = "AIASSISTANT_MCP_RPM";

    // UI
    public const string Theme = "AIASSISTANT_THEME";
    public const string UiE2E = "AIASSISTANT_UI_E2E";
    public const string UiE2EShow = "AIASSISTANT_UI_E2E_SHOW";
    public const string UiE2EOutput = "AIASSISTANT_UI_E2E_OUTPUT";

    // 测试与诊断
    public const string SoakDays = "AIASSISTANT_SOAK_DAYS";
    public const string RealSoakMinutes = "AIASSISTANT_REAL_SOAK_MINUTES";
    public const string MacHelperE2E = "AIASSISTANT_MAC_HELPER_E2E";
    public const string PortalE2E = "AIASSISTANT_PORTAL_E2E";
    public const string LinuxBackend = "AIASSISTANT_LINUX_BACKEND";
    public const string WaylandPipeWire = "AIASSISTANT_WAYLAND_PIPEWIRE";

    /// <summary>Resolves any suffixed variable as a model secret; never surface it in UI or logs.</summary>
    public const string TestSecretPrefix = "AIASSISTANT_TEST_SECRET_";
}
