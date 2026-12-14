using System.Globalization;
using System.Text.Json;
using QatFarm.Mobile.Data;
using SQLite;

namespace QatFarm.Mobile.Services;

public sealed record ArchiveField(string Name, string Value, string? Previous=null);
public sealed record ArchiveLine(string Key,string Group,string Subject,string Action,string Reference,
    DateTime Time, bool Imported, IReadOnlyList<ArchiveField> Fields)
{
    public string Verb=>Action switch
    {
        "SNAPSHOT"=>"أرشفة أولية","INSERT"=>"إضافة","DELETE"=>"حذف","RESTORE"=>"إعادة تفعيل",_=>"تعديل"
    };
    public string Clock=>Time.ToString("hh:mm tt",ArchiveReport.Arabic);
    public bool Matches(string query)=>string.IsNullOrWhiteSpace(query) ||
        new[]{Group,Subject,Reference,Verb}.Concat(Fields.SelectMany(f=>new[]{f.Value,f.Previous??""}))
        .Any(s=>s.Contains(query.Trim(),StringComparison.OrdinalIgnoreCase));
}

public sealed record ArchiveReport(DateTime Anchor,bool Monthly,IReadOnlyList<ArchiveLine> Lines)
{
    // Yemen uses UTC+3 year-round. Do not shift local document dates or .NET ticks.
    internal static readonly CultureInfo Arabic=CultureInfo.GetCultureInfo("ar-YE");
    public static DateTime Today=>DateTime.UtcNow.AddHours(3).Date;
    public string Title=>Monthly?"سجل العمليات الشهري":"سجل العمليات اليومي";
    public string Period=>DayLabel(Anchor,Monthly);
    public string Code=>Anchor.ToString(Monthly?"yyyy-MM":"yyyy-MM-dd",CultureInfo.InvariantCulture);
    public static string DayLabel(DateTime day,bool month=false)=>day.ToString(month?"MMMM yyyy":"d MMMM yyyy",Arabic);
    public int Initial=>Lines.Count(x=>x.Action=="SNAPSHOT");
    public int Added=>Lines.Count(x=>x.Action=="INSERT");
    public int Deleted=>Lines.Count(x=>x.Action=="DELETE");
    public int Changed=>Lines.Count-Initial-Added-Deleted;
    public int Imported=>Lines.Count(x=>x.Imported);
    public string Totals=>$"إضافة {Added}  ·  تعديل أو إعادة تفعيل {Changed}  ·  حذف {Deleted}  ·  أرشفة أولية {Initial}";
    public ArchiveReport Filter(string action,string query)=>this with
    {
        Lines=Lines.Where(x=>(action=="" || x.Action==action || action=="IMPORTED"&&x.Imported) && x.Matches(query)).ToList()
    };
}

public static partial class LocalArchive
{
    public static async Task<ArchiveReport> ReadReportAsync(MobileDb store,AppSession session,DateTime day,bool monthly)
    {
        ArchiveReport? result=null;
        await store.ReadSnapshotAsync(c=>{
            session.RequireAdministrator(c);
            result=ReadReport(c,day,monthly);
        });
        return result!;
    }

    internal static DateTime LocalTime(ArchiveEvent row)=>
        DateTimeOffset.ParseExact(row.OccurredUtc,"yyyy-MM-dd'T'HH:mm:ss.fff'Z'",CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal).ToOffset(TimeSpan.FromHours(3)).DateTime;

    internal static ArchiveReport ReadReport(SQLiteConnection c,DateTime day,bool monthly)
    {
        var first=monthly?new DateTime(day.Year,day.Month,1):day.Date;
        var next=monthly?first.AddMonths(1):first.AddDays(1);
        static string Limit(DateTime value)=>value.AddHours(-3).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'",CultureInfo.InvariantCulture);
        var rows=c.Query<ArchiveEvent>("SELECT * FROM ArchiveEvents WHERE OccurredUtc>=? AND OccurredUtc<? ORDER BY OccurredUtc DESC,rowid DESC",Limit(first),Limit(next));
        return new(first,monthly,rows.Select(row=>Describe(c,row)).ToArray());
    }

    private static readonly Dictionary<string,string> Labels=new()
    {
        ["Name"]="الاسم",["Id"]="رقم السجل",["IsActive"]="الحالة",["IsDeleted"]="حالة الحذف",
        ["CreatedAt"]="تاريخ الإنشاء",["UpdatedAt"]="آخر تعديل",["OwnerName"]="اسم المالك",["Location"]="الموقع",
        ["Address"]="العنوان",["Phone"]="رقم الهاتف",["Region"]="المنطقة",["Notes"]="الملاحظات",
        ["OpeningBalance"]="الرصيد الافتتاحي",["CreditLimit"]="حد الائتمان",["Amount"]="المبلغ",
        ["FarmId"]="رقم المزرعة",["ExpenseTypeId"]="رقم نوع المصروف",["ExpenseDate"]="تاريخ المصروف",
        ["PaymentType"]="نوع السداد",["CreditorId"]="رقم الدائن",["PaidAmount"]="المبلغ المسدّد",["DueDate"]="تاريخ الاستحقاق",
        ["DebtStatus"]="حالة الدين",["ReceiptNumber"]="رقم السند",["CultivationExpenseId"]="رقم مصروف التربية",
        ["PaymentDate"]="تاريخ الدفع",["PaymentMethod"]="طريقة الدفع",["ReferenceNumber"]="رقم المرجع",
        ["InvoiceNumber"]="رقم الفاتورة",["CustomerId"]="رقم العميل",["InvoiceDate"]="تاريخ البيع",
        ["PaymentDueDate"]="تاريخ استحقاق السداد",["BuyerName"]="اسم المشتري",["BuyerPhone"]="هاتف المشتري",
        ["GrossAmount"]="إجمالي المبيعات",["InitialCash"]="المقبوض نقدًا عند البيع",["ZakatPercent"]="نسبة الزكاة",
        ["ZakatAfterExpenses"]="أساس الزكاة",["ZakatAmount"]="الزكاة",["ZakatStatus"]="حالة الزكاة",
        ["ZakatPaidAt"]="تاريخ سداد الزكاة",["ZakatPaymentReference"]="مرجع سداد الزكاة",
        ["TotalExpenses"]="إجمالي المصروفات",["NetAmount"]="صافي البيع",["AmountPaid"]="المبلغ المحصّل",
        ["AmountDue"]="المبلغ المتبقي",["PaymentStatus"]="حالة السداد",["Status"]="حالة الفاتورة",
        ["InvoiceId"]="رقم سجل الفاتورة",["SalesInvoiceId"]="رقم سجل فاتورة البيع",["QatTypeId"]="رقم الصنف",
        ["Quantity"]="الكمية",["UnitPrice"]="سعر الوحدة",["TotalPrice"]="إجمالي البند",
        ["Day"]="التاريخ",["Memo"]="البيان",["Debit"]="الحساب المدين",["Credit"]="الحساب الدائن",["Cents"]="قيمة السند",
        ["UserId"]="رقم المستخدم",["OwnerPercent"]="نسبة الملكية",["ShareOfPartnerPercent"]="المناصفة من حصة الشريك",
        ["StartDate"]="تاريخ بدء التصفية",["OpeningLoss"]="خسائر أول المدة",["Kind"]="نوع الحركة",
        ["PartnerFunded"]="تمويل الشريك",["Reference"]="مرجع السند",["FundingAccount"]="حساب التمويل",
        ["FundingSource"]="مصدر التمويل"
    };

    private static string Label(string key,string table)=>key switch
    {
        "Id" when table.EndsWith("Types",StringComparison.Ordinal)=>"رقم التصنيف",
        "Name" when table is "CultivationExpenseTypes" or "DailyExpenseTypes"=>"اسم المصروف",
        "Name" when table=="QatTypes"=>"اسم الصنف",
        "Name" when table=="Farms"=>"اسم المزرعة",
        "Name" when table=="Customers"=>"اسم العميل",
        "Name" when table=="Creditors"=>"اسم الدائن",
        _=>Labels.GetValueOrDefault(key,"تفصيل إضافي")
    };

    private static string Display(string key,string raw)
    {
        if(string.IsNullOrWhiteSpace(raw))return "—";
        string Choice(params string[] values)=>int.TryParse(raw,out int index)&&index>=0&&index<values.Length?values[index]:"غير محدد";
        if(key is "CreatedAt" or "UpdatedAt" or "ExpenseDate" or "DueDate" or "PaymentDate" or "InvoiceDate"
           or "PaymentDueDate" or "ZakatPaidAt" or "Day" or "StartDate")
        {
            if(!long.TryParse(raw,out var ticks)||ticks<=0||ticks>DateTime.MaxValue.Ticks)return "تاريخ غير متاح";
            var value=new DateTime(ticks);
            return ArchiveReport.DayLabel(value)+(value.TimeOfDay==TimeSpan.Zero?"":"، "+value.ToString("hh:mm tt",ArchiveReport.Arabic));
        }
        if(decimal.TryParse(raw,NumberStyles.Float,CultureInfo.InvariantCulture,out var number))
        {
            switch(key)
            {
                case "Amount" or "OpeningBalance" or "CreditLimit" or "PaidAmount" or "GrossAmount" or "InitialCash"
                    or "ZakatAmount" or "TotalExpenses" or "NetAmount" or "AmountPaid" or "AmountDue" or "UnitPrice"
                    or "TotalPrice" or "OpeningLoss" or "PartnerFunded": return ArabicNumbers.Money(number);
                case "Cents":return ArabicNumbers.Money(number/100m);
                case "Quantity":return ArabicNumbers.Count(number);
                case "ZakatPercent" or "OwnerPercent" or "ShareOfPartnerPercent":return ArabicNumbers.Percent(number);
            }
        }
        return key switch
        {
            "IsActive"=>Choice("متوقف","نشط"),
            "IsDeleted"=>Choice("غير محذوف","محذوف"),
            "Status"=>Choice("مسودة","مرحّلة","ملغاة"),
            "DebtStatus"=>Choice("دون دين","غير مسدّد","مسدّد جزئيًا","مسدّد"),
            "PaymentType"=>Choice("نقدي","آجل","جزئي"),
            "PaymentMethod"=>Choice("نقدي","تحويل","آجل","مختلط"),
            "PaymentStatus"=>Choice("غير مسدّد","مسدّد جزئيًا","مسدّد"),
            "ZakatStatus"=>Choice("معلّقة","مسدّدة","غير مستحقة"),
            "ZakatAfterExpenses"=>Choice("قبل خصم المصروفات","بعد خصم المصروفات"),
            "Kind"=>new FarmPartnerMovement{Kind=raw}.Label,
            "FundingAccount"=>raw switch{"cash"=>"الصندوق","bank"=>"البنك","personal"=>"أموال شخصية",_=>"غير محدد"},
            "Credit" or "Debit"=>Ledger.Accounts.TryGetValue(raw,out var account)?account+" · "+raw:raw,
            _=>raw
        };
    }

    internal static ArchiveLine Describe(SQLiteConnection c,ArchiveEvent row)
    {
        ValidateEvent(c,row);
        static Dictionary<string,string> Data(string? json)
        {
            if(json==null)return [];
            using var doc=JsonDocument.Parse(json);
            return doc.RootElement.EnumerateObject().ToDictionary(x=>x.Name,x=>x.Value.ValueKind switch
            {
                JsonValueKind.True=>"1",JsonValueKind.False=>"0",_=>x.Value.ToString()
            });
        }
        var previous=Data(row.OldJson);
        var current=Data(row.NewJson);
        var primary=current.Count>0?current:previous;
        var action=row.ActionName;
        if(action=="UPDATE" && previous.GetValueOrDefault("IsDeleted")!=current.GetValueOrDefault("IsDeleted"))
            action=current.GetValueOrDefault("IsDeleted")=="1"?"DELETE":"RESTORE";
        var title=new[]{"Name","InvoiceNumber","ReceiptNumber","ReferenceNumber","Reference","Memo","BuyerName"}
            .Select(k=>primary.GetValueOrDefault(k)).FirstOrDefault(v=>!string.IsNullOrWhiteSpace(v));
        var pk=primary.ContainsKey("Id")?"Id":"FarmId";
        var label=Tables[row.TableName].Label;
        var fields=new List<ArchiveField>();
        var keys=primary.Keys.Concat(previous.Keys).Distinct().OrderBy(k=>k switch
        {
            "Name"=>0,"Id"=>1,"IsActive"=>2,"CreatedAt"=>90,"UpdatedAt"=>91,"IsDeleted"=>92,_=>5
        });
        foreach(var key in keys)
        {
            var old=previous.GetValueOrDefault(key,"");
            var value=primary.GetValueOrDefault(key,"");
            if(row.ActionName=="UPDATE" && old==value && key!=pk)continue;
            if(value=="" && old=="" && key!="UpdatedAt")continue;
            string? before=row.ActionName=="UPDATE" && old!=value?Display(key,old):null;
            fields.Add(new(Label(key,row.TableName),Display(key,value),before));
        }
        return new(row.TableName,label,title??(Label(pk,row.TableName)+" "+primary[pk]),
                   action,row.EventId,LocalTime(row),row.Imported!=0,fields);
    }
}
