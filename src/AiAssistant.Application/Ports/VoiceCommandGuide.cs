namespace AiAssistant.Application.Ports;

/// <summary>
/// Product-level inventory of the operations the assistant can perform by voice. Phrase matching
/// lives in the voice parser; this list is the single source for the voice page and for the spoken
/// "帮助" reply, so the two surfaces cannot claim different command sets.
/// </summary>
public static class VoiceCommandGuide
{
    /// <summary>One group of related commands as shown on the voice page.</summary>
    public sealed record Group(string Title, IReadOnlyList<string> Phrases);

    public static IReadOnlyList<Group> Groups { get; } =
    [
        new("采集", ["暂停采集", "恢复采集", "立即采集"]),
        new("报告", ["生成日报", "生成昨天的日报", "生成周报", "打开日报", "打开周报"]),
        new("页面", ["打开时间线", "打开检索", "打开采集", "打开语音", "打开数据", "打开诊断"]),
        new("问答", ["问一下 昨天做了什么"]),
        new("应用", ["帮助", "退出应用（二次确认）"])
    ];

    /// <summary>
    /// Kept short on purpose: TTS reads this inside the command window, and a full inventory would
    /// take longer to speak than the window the user is listening in.
    /// </summary>
    public static string SpokenHelp { get; } =
        "可以说：生成日报、生成周报、暂停采集、恢复采集、立即采集、打开时间线、打开检索、打开日报、打开数据、帮助；提问先说问一下。";
}
