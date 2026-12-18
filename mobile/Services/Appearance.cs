using Microsoft.Maui.Storage;
namespace QatFarm.Mobile.Services;

public sealed class Appearance
{
    public static readonly IReadOnlyDictionary<string,string> Pages=new Dictionary<string,string>
    {
        ["Accounting"]="المحاسبة العامة",
        ["AnalyticalReports"]="التقارير المحاسبية التحليلية",
        ["Audit"]="سجل التدقيق",
        ["Creditors"]="الدائنون والموردون",
        ["Cultivation"]="خسائر التربية وديونها",
        ["Customers"]="العملاء والديون",
        ["Farms"]="المزارع",
        ["Home"]="لوحة التحكم",
        ["Edit"]="تعديل فاتورة البيع",
        ["InvoiceEdit"]="فاتورة بيع جديدة",
        ["Invoices"]="الفواتير",
        ["LocalArchive"]="الأرشيف المحلي والملفات المقروءة",
        ["More"]="المزيد",
        ["Privacy"]="سياسة الخصوصية",
        ["Records"]="جلب السجلات",
        ["Reports"]="التقارير السنوية",
        ["Settings"]="الإعدادات والنسخ الاحتياطي",
        ["Sync"]="مزامنة الجوالات",
        ["Update"]="تحديث التطبيق",
        ["Users"]="إدارة المستخدمين",
        ["Zakat"]="الزكاة المعلقة"
    };
    public event Action? Changed;
    private static readonly string[] Fonts=["sans","kufi","naskh","system"],Sizes=["auto","small","medium","large"],
        Schemes=["ivory","dark","auto"],Accents=["gold","copper","mint"];
    private static string Choice(string name,string fallback,string[] allowed)
    {
        var value=Preferences.Default.Get(name,fallback);
        return allowed.Contains(value)?value:fallback;
    }
    public string Title(string key)
    {
        var fallback=Pages.GetValueOrDefault(key,"عواد سوفت");
        var title=Preferences.Default.Get("title."+key,fallback);
        return string.IsNullOrWhiteSpace(title)?fallback:title;
    }
    public string Font=>Choice("awad.font","sans",Fonts);
    public string Size=>Choice("awad.size","auto",Sizes);
    public string Scheme=>Choice("awad.scheme","ivory",Schemes);
    public string Accent=>Choice("awad.accent","gold",Accents);

    public void Apply(string font,string size,string scheme,string accent)
    {
        if(!Fonts.Contains(font)||!Sizes.Contains(size)||!Schemes.Contains(scheme)||!Accents.Contains(accent))
            throw new ArgumentException("خيار مظهر غير صالح.");
        Preferences.Default.Set("awad.font",font);
        Preferences.Default.Set("awad.size",size);
        Preferences.Default.Set("awad.scheme",scheme);
        Preferences.Default.Set("awad.accent",accent);
        Changed?.Invoke();
    }
    public void Rename(string page,string title)
    {
        if(!Pages.ContainsKey(page))throw new ArgumentException("صفحة غير معروفة.");
        title=string.IsNullOrWhiteSpace(title)?Pages[page]:title.Trim();
        var elements=new System.Globalization.StringInfo(title);
        if(elements.LengthInTextElements>50)title=elements.SubstringByTextElements(0,50);
        Preferences.Default.Set("title."+page,title);
        Changed?.Invoke();
    }
    public void Reset()
    {
        foreach(var page in Pages.Keys) Preferences.Default.Remove("title."+page);
        Apply("sans","auto","ivory","gold");
    }
}
