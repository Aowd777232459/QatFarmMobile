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
        ["Reports"]="التقارير السنوية",
        ["Settings"]="الإعدادات والنسخ الاحتياطي",
        ["Sync"]="مزامنة الجوالات",
        ["Users"]="إدارة المستخدمين",
        ["Zakat"]="الزكاة المعلقة"
    };
    public event Action? Changed;
    public string Title(string key)=>Preferences.Default.Get("title."+key,Pages[key]);
    public string Font=>Preferences.Default.Get("awad.font","sans");
    public string Size=>Preferences.Default.Get("awad.size","auto");
    public string Scheme=>Preferences.Default.Get("awad.scheme","ivory");
    public string Accent=>Preferences.Default.Get("awad.accent","gold");

    public void Apply(string font,string size,string scheme,string accent)
    {
        Preferences.Default.Set("awad.font",font);
        Preferences.Default.Set("awad.size",size);
        Preferences.Default.Set("awad.scheme",scheme);
        Preferences.Default.Set("awad.accent",accent);
        Changed?.Invoke();
    }
    public void Rename(string page,string title)
    {
        Preferences.Default.Set("title."+page,string.IsNullOrWhiteSpace(title)?Pages[page]:title.Trim());
        Changed?.Invoke();
    }
    public void Reset()
    {
        foreach(var page in Pages.Keys) Preferences.Default.Remove("title."+page);
        Apply("sans","auto","ivory","gold");
    }
}
