using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AiAssistant.Application.Ports;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Extensions.Logging;

namespace AiAssistant.Summarization;

/// <summary>Conservative thresholds; precision matters more than recalling every short call.</summary>
public sealed class MeetingReviewOptions
{
    /// <summary>Candidate rows separated by more than this start a new meeting.</summary>
    public TimeSpan CandidateGap { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Automatic slices shorter than this are ignored; manual anchors always survive.</summary>
    public TimeSpan MinAutoDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Two independent strong rows, or one strong row plus a transcript, are required.</summary>
    public int MinStrongCandidates { get; init; } = 2;

    /// <summary>Upper bound on evidence rows sent to the model.</summary>
    public int MaxPromptEvidence { get; init; } = 20;
}

/// <summary>
/// Derives meeting slices from window/browser/transcript events and asks the model for a short,
/// citation-checked summary. Slices and summaries are computed on demand and never persisted, so
/// deleting a row (or a whole date) immediately removes it from the meeting view.
/// </summary>
public sealed partial class MeetingReviewService : IMeetingReviewService
{
    private static readonly string[] StrongAppTokens =
    [
        "zoom", "webex", "tencent meeting", "腾讯会议", "google meet", "voov", "facetime"
    ];

    private static readonly string[] AmbiguousAppTokens =
    [
        "teams", "ms-teams", "slack", "dingtalk", "钉钉", "feishu", "飞书", "lark",
        "wecom", "企业微信"
    ];

    // Browser windows only qualify through a specific meeting title or the browser-tab host rule;
    // a Google Docs tab titled “weekly meeting notes” must not become a meeting.
    private static readonly string[] BrowserAppTokens =
    [
        "chrome", "firefox", "edge", "safari", "brave", "arc", "opera"
    ];

    // Product names are specific enough for any app; generic Chinese meeting words are not,
    // because a Word document called “视频会议安排” must not become a meeting.
    private static readonly string[] SpecificTitlePhrases =
    [
        "zoom meeting", "zoom webinar", "google meet", "microsoft teams meeting",
        "teams meeting", "webex meeting", "腾讯会议", "钉钉会议", "飞书会议"
    ];

    /// <summary>Only trusted for browsers and collaboration apps, never for documents/IDEs.</summary>
    private static readonly string[] GenericTitlePhrases =
    [
        "meet - ", "meeting - ", "视频会议", "语音会议", "电话会议", "线上会议",
        "会议进行中", "meeting in progress", "huddle", "call with"
    ];

    private static readonly string[] CollaborationTitlePhrases =
    [
        "meeting", "webinar", "huddle", "call with", "会议", "通话"
    ];

    private static readonly string[] MeetingHosts =
    [
        "meet.google.com", "zoom.us", "teams.microsoft.com", "teams.live.com", "webex.com",
        "meeting.tencent.com", "voovmeeting.com", "meetings.dingtalk.com", "vc.feishu.cn",
        "meeting.feishu.cn"
    ];

    private readonly IModelGateway _model;
    private readonly ITextRedactor _redactor;
    private readonly ILogger<MeetingReviewService> _logger;
    private readonly ModelEndpointTier _tier;
    private readonly MeetingReviewOptions _options;
    private readonly ReportEventCollector _collector;

    public MeetingReviewService(
        IEventRepository events,
        IModelGateway model,
        ITextRedactor redactor,
        ILogger<MeetingReviewService> logger,
        ModelEndpointTier tier = ModelEndpointTier.LocalOffline,
        MeetingReviewOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(logger);
        _model = model;
        _redactor = redactor;
        _logger = logger;
        _tier = tier;
        _options = options ?? new MeetingReviewOptions();
        _collector = new ReportEventCollector(events);
    }

    public bool CanSummarize => _model.Capability.IsOperational;

    public async Task<IReadOnlyList<MeetingSlice>> ListMeetingsAsync(
        DateOnly localDate,
        CancellationToken ct = default)
    {
        var ordered = new List<ActivityEvent>();
        await foreach (var item in _collector.QueryAllAsync(new EventQuery(LocalDate: localDate), ct))
        {
            if (item.Source is SourceKind.WindowActivity or SourceKind.BrowserTab or SourceKind.MicrophoneAudio)
            {
                ordered.Add(item);
            }
        }

        ordered.Sort(static (left, right) =>
        {
            var byTime = left.Timestamp.OccurredAtUtc.CompareTo(right.Timestamp.OccurredAtUtc);
            return byTime != 0 ? byTime : string.CompareOrdinal(left.Id, right.Id);
        });
        return Detect(ordered, localDate);
    }

    public async Task<MeetingSummary> SummarizeAsync(
        MeetingSlice meeting,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        if (!CanSummarize)
        {
            return Degraded(meeting.Id, "none", "model-unavailable");
        }

        var selected = SelectPromptEvidence(meeting);
        if (selected.Length == 0)
        {
            return Degraded(meeting.Id, "none", "no-evidence");
        }

        var evidenceBlock = new StringBuilder();
        for (var index = 0; index < selected.Length; index++)
        {
            var item = selected[index];
            evidenceBlock.AppendLine(CultureInfo.InvariantCulture,
                $"[E{index + 1}] {item.OccurredAtUtc.ToLocalTime():HH:mm} [{SourceLabel(item.Source)}] {item.AppName} | {item.WindowTitle} | {Excerpt(item.Text)}");
        }

        const string systemPrompt =
            """
            你是本机会议纪要助手。只能使用提供的证据，禁止编造。
            输出 3-5 行，每行以「决策：」「待办：」或「讨论：」开头；每条结尾必须引用证据编号，如 [E1]。
            没有证据支撑的内容不要输出。使用简体中文，不要输出 Markdown 表格或额外标题。
            """;
        var userPrompt =
            $"会议：{meeting.Title}\n时间：{meeting.StartedAtUtc.ToLocalTime():HH:mm}-{meeting.EndedAtUtc.ToLocalTime():HH:mm}\n证据：\n{evidenceBlock}";

        try
        {
            var response = await _model.CompleteAsync(
                new ModelCompletionRequest(
                    systemPrompt,
                    userPrompt,
                    Tier: _tier,
                    Purpose: "meeting-summary",
                    Temperature: 0.1,
                    MaxOutputTokens: 900),
                ct);

            var points = ParsePoints(response.Text, selected);
            if (points.Count < 3)
            {
                // One corrective pass: some local models return only two conclusions even when
                // asked for 3-5. Keep the better response, and never invent an uncited point.
                try
                {
                    var retry = await _model.CompleteAsync(
                        new ModelCompletionRequest(
                            systemPrompt + "\n上次输出少于 3 条；本次必须输出 3-5 条可引用结论。",
                            userPrompt,
                            Tier: _tier,
                            Purpose: "meeting-summary-retry",
                            Temperature: 0.1,
                            MaxOutputTokens: 900),
                        ct);
                    var retryPoints = ParsePoints(retry.Text, selected);
                    if (retryPoints.Count > points.Count)
                    {
                        response = retry;
                        points = retryPoints;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug("Meeting summary retry degraded with {ExceptionType}.", ex.GetType().Name);
                }
            }

            if (points.Count == 0)
            {
                return Degraded(meeting.Id, response.ModelId, "uncited-model-output");
            }

            return new MeetingSummary(meeting.Id, response.ModelId, false, null, points);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Meeting summary degraded with {ExceptionType}.", ex.GetType().Name);
            return Degraded(meeting.Id, "none", "model-unavailable");
        }
    }

    private List<MeetingSlice> Detect(IReadOnlyList<ActivityEvent> ordered, DateOnly localDate)
    {
        var candidates = new List<Candidate>();
        foreach (var item in ordered)
        {
            if (Match(item) is { } match)
            {
                candidates.Add(new Candidate(item, match));
            }
        }

        var slices = new List<MeetingSlice>();
        var group = new List<Candidate>();
        foreach (var candidate in candidates)
        {
            if (group.Count > 0 &&
                candidate.Event.Timestamp.OccurredAtUtc - group[^1].Event.Timestamp.OccurredAtUtc > _options.CandidateGap)
            {
                AddIfQualified(group, ordered, localDate, slices);
                group = [];
            }

            group.Add(candidate);
        }

        AddIfQualified(group, ordered, localDate, slices);
        return slices;
    }

    private void AddIfQualified(
        List<Candidate> group,
        IReadOnlyList<ActivityEvent> ordered,
        DateOnly localDate,
        List<MeetingSlice> slices)
    {
        if (group.Count == 0)
        {
            return;
        }

        var first = group[0].Event;
        var last = group[^1].Event;
        var start = first.Timestamp.OccurredAtUtc;
        var end = EndOf(last, ordered);

        // Meeting audio can continue after the last meaningful window title change; include a
        // bounded tail so the transcript still belongs to the meeting.
        foreach (var transcript in ordered.Where(item =>
                     item.Source == SourceKind.MicrophoneAudio &&
                     item.Timestamp.OccurredAtUtc >= start &&
                     item.Timestamp.OccurredAtUtc <= last.Timestamp.OccurredAtUtc + _options.CandidateGap))
        {
            var transcriptEnd = transcript.Timestamp.OccurredAtUtc + TimeSpan.FromMinutes(1);
            if (transcriptEnd > end)
            {
                end = transcriptEnd;
            }
        }

        if (end <= start)
        {
            return;
        }

        var evidence = ordered
            .Where(item => item.Timestamp.OccurredAtUtc >= start && item.Timestamp.OccurredAtUtc <= end)
            .Select(ToEvidence)
            .ToArray();
        var transcripts = evidence.Where(item => item.Source == SourceKind.MicrophoneAudio).ToArray();
        var manual = group.Any(item => item.Match.IsManual);
        var strongCount = group.Count(item => item.Match.Strong);

        if (!manual)
        {
            var longEnough = end - start >= _options.MinAutoDuration;
            var corroborated = strongCount >= _options.MinStrongCandidates ||
                               (strongCount >= 1 && transcripts.Length >= 1);
            if (!longEnough || !corroborated)
            {
                return;
            }
        }

        var reasons = group
            .Select(item => item.Match.Reason)
            .Append(manual ? "用户手动标记" : null)
            .Where(reason => !string.IsNullOrWhiteSpace(reason))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();
        var apps = evidence
            .Select(item => item.AppName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        // Prefer a window/browser anchor for the title; a transcript-only manual marker still works.
        var titleEvent = group
            .Select(item => item.Event)
            .FirstOrDefault(item => item.Source != SourceKind.MicrophoneAudio) ?? first;
        var title = string.IsNullOrWhiteSpace(titleEvent.WindowTitle) ? titleEvent.AppName : titleEvent.WindowTitle;

        slices.Add(new MeetingSlice(
            first.Id,
            localDate,
            start,
            end,
            title.Trim(),
            apps,
            manual,
            reasons,
            evidence,
            transcripts));
    }

    private static MeetingEvidence ToEvidence(ActivityEvent item) =>
        new(
            item.Id,
            item.Timestamp.OccurredAtUtc,
            item.Timestamp.LocalDate,
            item.Source,
            item.AppName,
            item.WindowTitle,
            item.Summary ?? item.ExtractedText,
            item.MediaRef is not null);

    private static MeetingMatch? Match(ActivityEvent item)
    {
        if (MeetingMetadata.IsManual(item.Metadata))
        {
            return new MeetingMatch(IsManual: true, Strong: true, "用户手动标记");
        }

        if (item.Source == SourceKind.MicrophoneAudio)
        {
            // A transcript alone is not a meeting (voice memo), but it can bridge two window
            // snapshots whose titles did not change for more than the candidate gap.
            return new MeetingMatch(false, false, "会议转录活动");
        }

        if (item.Source == SourceKind.BrowserTab)
        {
            var host = item.Metadata.TryGetValue("browser.host", out var value)
                ? value.Trim().TrimEnd('.').ToLowerInvariant()
                : string.Empty;
            if (MeetingHosts.Any(candidate => HostMatches(host, candidate)))
            {
                return new MeetingMatch(false, true, $"浏览器会议域名：{host}");
            }

            var audible = item.Metadata.TryGetValue("browser.audible", out var audibleValue) &&
                          string.Equals(audibleValue, "true", StringComparison.OrdinalIgnoreCase);
            if (audible && (ContainsSpecificTitle(item.WindowTitle) || ContainsGenericTitle(item.WindowTitle)))
            {
                return new MeetingMatch(false, true, "浏览器会议标题（有声）");
            }

            return null;
        }

        if (item.Source != SourceKind.WindowActivity)
        {
            return null;
        }

        var app = item.AppName;
        var title = item.WindowTitle;
        if (StrongAppTokens.Any(token => Contains(app, token)))
        {
            return new MeetingMatch(false, true, $"会议应用：{app}");
        }

        if (ContainsSpecificTitle(title))
        {
            return new MeetingMatch(false, true, $"会议标题：{title}");
        }

        var isBrowser = BrowserAppTokens.Any(token => Contains(app, token));
        var isCollaboration = AmbiguousAppTokens.Any(token => Contains(app, token));
        if ((isBrowser || isCollaboration) && ContainsGenericTitle(title))
        {
            return new MeetingMatch(false, true, $"会议标题：{title}");
        }

        if (isBrowser)
        {
            return null;
        }

        if (isCollaboration &&
            CollaborationTitlePhrases.Any(phrase => Contains(title, phrase)))
        {
            return new MeetingMatch(false, true, $"协作应用会议标题：{title}");
        }

        return null;
    }

    private static bool ContainsSpecificTitle(string title) =>
        SpecificTitlePhrases.Any(phrase => Contains(title, phrase));

    private static bool ContainsGenericTitle(string title) =>
        GenericTitlePhrases.Any(phrase => Contains(title, phrase));

    private static bool Contains(string value, string token) =>
        value.Contains(token, StringComparison.OrdinalIgnoreCase);

    private static bool HostMatches(string host, string knownHost)
    {
        if (host.Length == 0)
        {
            return false;
        }

        return string.Equals(host, knownHost, StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith($".{knownHost}", StringComparison.OrdinalIgnoreCase);
    }

    private DateTimeOffset EndOf(ActivityEvent last, IReadOnlyList<ActivityEvent> ordered)
    {
        if (last.EndedAtUtc is { } ended && ended > last.Timestamp.OccurredAtUtc)
        {
            return ended;
        }

        var next = ordered.FirstOrDefault(item =>
            item.Timestamp.OccurredAtUtc > last.Timestamp.OccurredAtUtc);
        if (next is not null &&
            next.Timestamp.OccurredAtUtc - last.Timestamp.OccurredAtUtc <= _options.CandidateGap)
        {
            return next.Timestamp.OccurredAtUtc;
        }

        return last.Timestamp.OccurredAtUtc + TimeSpan.FromMinutes(1);
    }

    private MeetingEvidence[] SelectPromptEvidence(MeetingSlice meeting)
    {
        var selected = new List<MeetingEvidence>();
        var transcripts = meeting.Evidence
            .Where(item => item.Source == SourceKind.MicrophoneAudio)
            .ToArray();
        var others = meeting.Evidence
            .Where(item => item.Source != SourceKind.MicrophoneAudio)
            .ToArray();

        // Spread the transcript sample across the meeting instead of taking only its start or end.
        var transcriptBudget = Math.Min(12, transcripts.Length);
        if (transcripts.Length > 0)
        {
            for (var index = 0; index < transcriptBudget; index++)
            {
                var position = transcriptBudget == 1
                    ? 0
                    : (int)Math.Round(index * (transcripts.Length - 1d) / (transcriptBudget - 1d));
                selected.Add(transcripts[position]);
            }
        }

        var windowBudget = Math.Max(0, Math.Min(8, _options.MaxPromptEvidence - selected.Count));
        if (others.Length > 0 && windowBudget > 0)
        {
            for (var index = 0; index < windowBudget; index++)
            {
                var position = windowBudget == 1
                    ? 0
                    : (int)Math.Round(index * (others.Length - 1d) / (windowBudget - 1d));
                selected.Add(others[position]);
            }
        }

        return selected
            .DistinctBy(item => item.EventId, StringComparer.Ordinal)
            .OrderBy(item => item.OccurredAtUtc)
            .Take(_options.MaxPromptEvidence)
            .ToArray();
    }

    private static List<MeetingSummaryPoint> ParsePoints(string text, MeetingEvidence[] evidence)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var conclusions = new List<string>();
        var current = new StringBuilder();
        foreach (var rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var startsItem = line.StartsWith("- ", StringComparison.Ordinal) ||
                             line.StartsWith("* ", StringComparison.Ordinal) ||
                             line.StartsWith("• ", StringComparison.Ordinal) ||
                             NumberedItemRegex().IsMatch(line) ||
                             ConclusionPrefixRegex().IsMatch(line);
            // Some models emit one uncited paragraph; when consecutive lines each carry a citation,
            // treat them as separate conclusions instead of collapsing everything into one point.
            if (!startsItem &&
                CitationRegex().IsMatch(line) &&
                current.Length > 0 &&
                CitationRegex().IsMatch(current.ToString()))
            {
                startsItem = true;
            }

            if (startsItem)
            {
                if (current.Length > 0)
                {
                    conclusions.Add(current.ToString().Trim());
                }

                current.Clear();
                line = StripItemPrefix(line);
            }

            if (current.Length > 0)
            {
                current.Append(' ');
            }

            current.Append(line);
        }

        if (current.Length > 0)
        {
            conclusions.Add(current.ToString().Trim());
        }

        var points = new List<MeetingSummaryPoint>();
        foreach (var conclusion in conclusions)
        {
            var citedIds = CitationRegex().Matches(conclusion)
                .Select(match => int.TryParse(
                    match.Groups[1].Value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var index)
                    ? index
                    : 0)
                .Where(index => index > 0 && index <= evidence.Length)
                .Distinct()
                .Select(index => evidence[index - 1])
                .ToArray();
            if (citedIds.Length == 0)
            {
                continue;
            }

            var clean = CitationBracketRegex().Replace(conclusion, string.Empty);
            clean = CitationRegex().Replace(clean, string.Empty).Replace("  ", " ", StringComparison.Ordinal).Trim();
            if (clean.Length == 0)
            {
                continue;
            }

            points.Add(new MeetingSummaryPoint(clean, citedIds));
            if (points.Count == 5)
            {
                break;
            }
        }

        return points;
    }

    private static string StripItemPrefix(string line)
    {
        var stripped = line.StartsWith("- ", StringComparison.Ordinal) ||
                       line.StartsWith("* ", StringComparison.Ordinal) ||
                       line.StartsWith("• ", StringComparison.Ordinal)
            ? line[2..]
            : NumberedItemRegex().Replace(line, string.Empty);
        return stripped.Trim();
    }

    private static string SourceLabel(SourceKind source) => source switch
    {
        SourceKind.MicrophoneAudio => "转录",
        SourceKind.BrowserTab => "浏览器",
        _ => "窗口"
    };

    private string Excerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "（无文本）";
        }

        var redacted = _redactor.Redact(text).Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return redacted.Length <= 300 ? redacted : redacted[..300];
    }

    private static MeetingSummary Degraded(string meetingId, string modelId, string reason) =>
        new(meetingId, modelId, true, reason, []);

    private sealed record MeetingMatch(bool IsManual, bool Strong, string Reason);

    private sealed record Candidate(ActivityEvent Event, MeetingMatch Match);

    [GeneratedRegex(@"\bE(\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CitationRegex();

    [GeneratedRegex(@"\[\s*E\d+(?:\s*[,，]\s*E\d+)*\s*\]", RegexOptions.CultureInvariant)]
    private static partial Regex CitationBracketRegex();

    [GeneratedRegex(@"^\d+[\.\)]\s+", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedItemRegex();

    [GeneratedRegex(
        @"^(决策|待办|讨论|决定|行动项|decision|to-?do|discussion|action)\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConclusionPrefixRegex();
}
