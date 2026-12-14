using System.Globalization;
using System.Text.Json;
using Microsoft.Maui.Storage;
using SshWorkbench.Core;

namespace ApexShell.Mobile;

// 与桌面 Ui 同构的移动端文案层：
//   · 静态构造把 CoreMessages.Translate 指向本类，保证 Core 内部文案跟随 UI 语言；
//   · 词表直接复用 src/App/Locales/*.json（键是中文原文），不另写一份；
//   · 语言选择存在 Preferences（非加密），**不写工作区目录**，避免移动端写坏桌面工作区；
//     保存的是用户选择原文（可能是 "system"），读取时动态解析，重启后仍保留「跟随系统」语义。
internal static class MobileStrings
{
    private const string LanguageKey = "apexshell.mobile.language";
    private const string SystemLanguage = "system";

    private static readonly Lazy<Dictionary<string, string>> english = new(() => LoadCatalog(".en.json"));
    private static readonly Lazy<Dictionary<string, string>> traditional = new(() => LoadCatalog("zh-TW.json"));
    private static readonly int catalogFiles = CountCatalogFiles();
    private static volatile string language = "zh-CN";

    static MobileStrings() => CoreMessages.Translate = T;

    // 必须早于任何 Core 调用。MauiProgram.CreateMauiApp() 第一行调用。
    // Preferences 里存的是「用户选择」（可能是 "system"），这里每次启动动态解析成实际语言，
    // 与桌面 Ui.Resolve 语义完全一致。
    internal static void Initialize() => language = Resolve(Preferences.Default.Get(LanguageKey, SystemLanguage));

    // 实际生效的语言（zh-CN / en / zh-TW）—— "system" 永远不会出现在这里，
    // 与桌面 Ui.Language 的语义一致（桌面也是返回解析后的代码）。
    internal static string Language => language;

    // T2 只用于自检「32 个词表是否真的被编进移动程序集」：统计程序集里的 Locales/ 资源数，
    // 不依赖当前语言是否已触发 Lazy 加载（zh-CN 下 english/traditional 都不会被求值）。
    internal static int CatalogFiles => catalogFiles;

    private static int CountCatalogFiles() => typeof(MobileStrings).Assembly.GetManifestResourceNames()
        .Count(name => name.StartsWith("Locales/", StringComparison.Ordinal));

    internal static void SetLanguage(string? code)
    {
        // 保存归一化后的「选择」，而不是解析结果：
        // 用户选「跟随系统」时必须原样存 "system"，否则重启后会变成固定语言，语义丢失。
        var stored = code is "en" or "zh-TW" or "zh-CN" or SystemLanguage ? code : "zh-CN";
        Preferences.Default.Set(LanguageKey, stored);
        language = Resolve(stored);
    }

    // 与 src/App/Ui.cs 的 Ui.Resolve 逐条对齐：
    //   · en / zh-TW 原样返回；
    //   · 其余非 "system" 的值（含 null、空串、非法值）→ zh-CN（保持桌面行为）；
    //   · "system" → 按当前 UICulture：非 zh → en；Hant/-TW/-HK/-MO → zh-TW；其余 → zh-CN。
    internal static string Resolve(string? code)
    {
        if (code is "en" or "zh-TW") return code;
        if (code != SystemLanguage) return "zh-CN";
        var name = CultureInfo.CurrentUICulture.Name;
        if (!name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return "en";
        return name.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith("-TW", StringComparison.Ordinal) ||
               name.EndsWith("-HK", StringComparison.Ordinal) ||
               name.EndsWith("-MO", StringComparison.Ordinal) ? "zh-TW" : "zh-CN";
    }

    // 与 src/App/Ui.cs 的 T 完全同构：只翻 authored UI 文本，用户数据/终端输出永不进入这里。
    internal static string T(string text) => language switch
    {
        "en" => english.Value.GetValueOrDefault(text, text),
        "zh-TW" => traditional.Value.GetValueOrDefault(text, text),
        _ => text
    };

    // 与 Ui.LoadCatalog 同构：扫 Locales/ 前缀 + 后缀，Dictionary + TryAdd（后者不覆盖前者）。
    private static Dictionary<string, string> LoadCatalog(string suffix)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var assembly = typeof(MobileStrings).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith("Locales/", StringComparison.Ordinal) &&
                                    name.EndsWith(suffix, StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream is null) continue;
            var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
            if (entries is null) continue;
            foreach (var entry in entries) result.TryAdd(entry.Key, entry.Value);
        }
        return result;
    }
}
