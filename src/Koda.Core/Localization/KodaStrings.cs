using Koda.Core.Audio;
using Koda.Core.Config;
using Koda.Core.Interfaces;

namespace Koda.Core.Localization;

/// <summary>
/// Centralized bilingual localization helper (Simplified Chinese / English).
/// </summary>
public static class KodaStrings
{
    public static AppLanguage CurrentLanguage { get; private set; } = KodaConfig.DefaultLanguage();

    public static bool IsEnglish => CurrentLanguage == AppLanguage.EnUs;

    public static event Action<AppLanguage>? LanguageChanged;

    public static void Apply(AppLanguage language)
    {
        if (CurrentLanguage == language) return;
        CurrentLanguage = language;
        LanguageChanged?.Invoke(language);
    }

    public static string T(string zh, string en) => IsEnglish ? en : zh;

    public static string FormatGainAdvice(GainAdvice advice) => advice.Kind switch
    {
        GainAdviceKind.Pending => T("录音后将根据实际音量自动给出增益建议", "Speak once to get an automatic gain recommendation"),
        GainAdviceKind.Optimal => T($"当前音量合适（估算峰值 {advice.EstimatedPeakPercent}%）", $"Level looks good (est. peak {advice.EstimatedPeakPercent}%)"),
        GainAdviceKind.TooLoud when advice.RecommendedDb is double rec => T($"最近录音偏大，建议调至 {GainAdvisor.FormatDb(rec)}", $"Input is hot — recommend {GainAdvisor.FormatDb(rec)}"),
        GainAdviceKind.TooLoud => T("输入音量仍然偏大，建议说话时离遥控器稍远一点", "Input is still hot — speak slightly further from the remote"),
        GainAdviceKind.TooQuiet when advice.RecommendedDb is double rec => T($"最近录音偏小，建议调至 {GainAdvisor.FormatDb(rec)}", $"Input is quiet — recommend {GainAdvisor.FormatDb(rec)}"),
        GainAdviceKind.TooQuiet => T("输入音量仍然偏小，建议靠近正面下方麦克风孔说话", "Input is still quiet — speak closer to the front mic hole"),
        _ => advice.Summary
    };

    public static string FormatAudioHealth(AudioHealthState state, string rawDetail) => state switch
    {
        AudioHealthState.Ready => T("VB-CABLE 就绪", "VB-CABLE ready"),
        AudioHealthState.CableMissing => T("未检测到 VB-CABLE 虚拟声卡", "VB-CABLE virtual audio driver not found"),
        AudioHealthState.CableDisabled => T("VB-CABLE 播放端 (CABLE Input) 已禁用", "VB-CABLE playback (CABLE Input) is disabled"),
        AudioHealthState.CableOutputDisabled => T("VB-CABLE 录音端 (CABLE Output) 已禁用", "VB-CABLE mic (CABLE Output) is disabled"),
        _ => string.IsNullOrWhiteSpace(rawDetail) ? T("音频通道异常", "Audio path error") : rawDetail
    };

    public static string EngineName(DictationEngine engine) => engine switch
    {
        DictationEngine.WeChatInput => T("微信输入法", "WeChat Input"),
        DictationEngine.DoubaoInput => T("豆包输入法", "Doubao Input"),
        DictationEngine.WindowsDictation => T("Windows 语音输入", "Windows Voice Typing"),
        _ => T("其他自定义软件", "Custom App")
    };
}
