using Microsoft.Maui.Storage;

namespace QatFarm.Mobile.Services;

public static class AwadAppearance
{
    private const string Prefix = "awad.appearance.";
    public static event Action? Changed;
    public static IReadOnlyDictionary<string, string> Pages { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["home"] = "الرئيسية", ["farms"] = "المزارع", ["cultivation"] = "التربية والمصروفات",
            ["invoices"] = "الفواتير", ["invoice"] = "تحرير الفاتورة", ["customers"] = "العملاء",
            ["creditors"] = "الدائنون", ["accounting"] = "المحاسبة", ["reports"] = "التقارير",
            ["analytical-reports"] = "التقارير التحليلية", ["zakat"] = "إشعارات الزكاة",
            ["settings"] = "الإعدادات", ["more"] = "المزيد", ["local-archive"] = "الأرشيف",
            ["network-sales"] = "مبيعات الشبكة", ["audit"] = "سجل التدقيق", ["users"] = "المستخدمون",
            ["privacy"] = "الخصوصية"
        };
    public static string Theme => Read("theme", "gold") is "copper" ? "copper" : "gold";
    public static string Font => Read("font", "clear") is "classic" ? "classic" : "clear";
    public static string Size => Read("size", "standard") is "large" ? "large" : "standard";
    public static int ReminderHours => Preferences.Default.Get(Prefix + "reminder", 24) switch
    {
        1 => 1, 6 => 6, 168 => 168, _ => 24
    };
    public static string PageKey(string relative)
    {
        var first = relative.Split('/', '?', '#')[0].ToLowerInvariant();
        return first.Length == 0 ? "home" : first;
    }
    public static string Title(string page) => Pages.ContainsKey(page) ? Read("page." + page, "") : "";
    private static string Read(string key, string fallback) => Preferences.Default.Get(Prefix + key, fallback);
    public static void Save(string theme, string font, string size, int hours, string page, string? title)
    {
        Preferences.Default.Set(Prefix + "theme", theme == "copper" ? "copper" : "gold");
        Preferences.Default.Set(Prefix + "font", font == "classic" ? "classic" : "clear");
        Preferences.Default.Set(Prefix + "size", size == "large" ? "large" : "standard");
        Preferences.Default.Set(Prefix + "reminder", hours is 1 or 6 or 24 or 168 ? hours : 24);
        if (Pages.ContainsKey(page))
        {
            var clean = (title ?? "").Trim();
            if (clean.Length > 48) clean = clean[..48];
            Preferences.Default.Set(Prefix + "page." + page, clean);
        }
        Changed?.Invoke();
    }
}
