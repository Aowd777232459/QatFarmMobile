using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Globalization;
using Microsoft.Maui.Storage;
using SQLite;
using QatFarm.Mobile.Models;
#if ANDROID
using Android.Content;
using Android.Provider;
#endif

namespace QatFarm.Mobile.Services;

// A transactional outbox: triggers run in the same SQLite transaction as each
// financial mutation. A failed or rolled-back transaction cannot reach the archive.
public sealed class ArchiveEvent
{
    public string EventId { get; set; }="";
    public string TableName { get; set; }="";
    public string ActionName { get; set; }="";
    public string OccurredUtc { get; set; }="";
    public string? OldJson { get; set; }
    public string? NewJson { get; set; }
}
public static class LocalArchive
{
    private const string Folder="Download/QatFarmArchive/";
    private const string EnabledKey="QatFarmArchiveEnabled";
    private static readonly SemaphoreSlim ExportGate=new(1,1);
    private static readonly Dictionary<string,(long Size,long Time)> SeenPdf=new();
    public static bool Enabled { get=>Preferences.Default.Get(EnabledKey,false); set=>Preferences.Default.Set(EnabledKey,value); }
    public static string LastError { get; private set; }="";
    public static string LastSuccess { get; private set; }="";
    // Never export user credentials, settings/tokens, or generic audit JSON.
    private static readonly Dictionary<string,(string Label,Type Type)> Tables=new()
    {
        ["Farms"]=("المزارع",typeof(Farm)),["Customers"]=("العملاء",typeof(Customer)),["Creditors"]=("الدائنون",typeof(Creditor)),
        ["CultivationExpenseTypes"]=("أنواع مصروفات التربية",typeof(CultivationExpenseType)),["CultivationExpenses"]=("خسائر التربية",typeof(CultivationExpense)),
        ["CultivationDebtPayments"]=("سداد ديون التربية",typeof(CultivationDebtPayment)),["QatTypes"]=("الأصناف",typeof(QatType)),
        ["DailyExpenseTypes"]=("أنواع مصروفات البيع",typeof(DailyExpenseType)),["SalesInvoices"]=("فواتير المبيعات",typeof(SalesInvoice)),
        ["SalesInvoiceItems"]=("بنود الفاتورة",typeof(SalesInvoiceItem)),["InvoiceExpenses"]=("مصروفات الفاتورة",typeof(InvoiceExpense)),
        ["CustomerPayments"]=("سندات التحصيل",typeof(CustomerPayment)),["LedgerVouchers"]=("القيود المحاسبية",typeof(LedgerVoucher)),
        ["FarmSettlementPolicies"]=("إعدادات التصفية",typeof(FarmSettlementPolicy)),["FarmPartnerMovements"]=("الحساب الجاري والتطوير",typeof(FarmPartnerMovement))
    };
    private static string Q(string s)=>"\""+s.Replace("\"","\"\"")+"\"";
    private static string L(string s)=>"'"+s.Replace("'","''")+"'";
    public static Task InstallAsync(SQLiteAsyncConnection db)=>db.RunInTransactionAsync(Install);

    // Call this inside the caller's migration transaction, so schema, seeds and
    // archive triggers either all advance together or all roll back together.
    internal static void Install(SQLiteConnection c)
    {
        // All identifiers come from a fixed allow-list and the local table schema.
            c.Execute("CREATE TABLE IF NOT EXISTS ArchiveEvents (EventId TEXT PRIMARY KEY,TableName TEXT NOT NULL,ActionName TEXT NOT NULL,OccurredUtc TEXT NOT NULL,OldJson TEXT,NewJson TEXT)");
            c.Execute("CREATE TABLE IF NOT EXISTS ArchiveSeeded (TableName TEXT PRIMARY KEY)");
            foreach(var table in Tables.Keys)
            {
                if(c.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?",table)==0)continue;
                var allowed=c.GetMapping(Tables[table].Type).Columns.Select(column=>column.Name).ToHashSet(StringComparer.Ordinal);
                var cols=c.GetTableInfo(table).Select(x=>x.Name).Where(allowed.Contains).ToList();
                if(cols.Count==0)continue;
                string Json(string prefix)=>"json_object("+string.Join(",",cols.Select(x=>L(x)+","+prefix+Q(x)))+")";
                string Insert(string action,string oldValue,string newValue)=>
                    "INSERT INTO ArchiveEvents VALUES(lower(hex(randomblob(16))),"+L(table)+","+L(action)+",strftime('%Y-%m-%dT%H:%M:%fZ','now'),"+oldValue+","+newValue+")";
                foreach(var op in new[]{"INSERT","UPDATE","DELETE"})
                {
                    var trigger=Q("Archive_"+table+"_"+op);
                    c.Execute("DROP TRIGGER IF EXISTS "+trigger);
                    c.Execute("CREATE TRIGGER "+trigger+" AFTER "+op+" ON "+Q(table)+" BEGIN "+
                        Insert(op,op=="INSERT"?"NULL":Json("OLD."),op=="DELETE"?"NULL":Json("NEW."))+"; END");
                }
                if(c.ExecuteScalar<int>("SELECT COUNT(*) FROM ArchiveSeeded WHERE TableName=?",table)==0)
                {
                    c.Execute("INSERT INTO ArchiveEvents SELECT lower(hex(randomblob(16))),"+L(table)+",'SNAPSHOT',strftime('%Y-%m-%dT%H:%M:%fZ','now'),NULL,"+Json("")+" FROM "+Q(table));
                    c.Execute("INSERT INTO ArchiveSeeded VALUES(?)",table);
                }
            }
    }
    public static async Task RunAsync(SQLiteAsyncConnection db,CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            try{await FlushAsync(db,token);}
            catch(OperationCanceledException) when(token.IsCancellationRequested){break;}
            catch(Exception ex){LastError=ex.Message;}
            try{await Task.Delay(TimeSpan.FromSeconds(15),token);}
            catch(OperationCanceledException){break;}
        }
    }
    public static async Task<int> PendingAsync(SQLiteAsyncConnection db)=>
        await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ArchiveEvents");

    // A backup can contain an old outbox as well as application tables. Validate
    // that data independently: imported events must never turn credentials or
    // unknown columns into files in the public Downloads folder.
    internal static void ValidateEvent(SQLiteConnection db,ArchiveEvent e)
    {
        if(!Tables.TryGetValue(e.TableName,out var table) || !Guid.TryParseExact(e.EventId,"N",out _) ||
           !DateTimeOffset.TryParseExact(e.OccurredUtc,"yyyy-MM-dd'T'HH:mm:ss.fff'Z'",CultureInfo.InvariantCulture,
               DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out _))
            throw new InvalidDataException("عملية أرشيف غير صالحة؛ لم تُنشر بياناتها خارج التطبيق.");
        if(e.ActionName switch
        {
            "INSERT" or "SNAPSHOT"=>e.OldJson is not null||e.NewJson is null,
            "UPDATE"=>e.OldJson is null||e.NewJson is null,
            "DELETE"=>e.OldJson is null||e.NewJson is not null,
            _=>true
        })throw new InvalidDataException("نوع عملية الأرشيف أو محتواها غير صالح.");
        var map=db.GetMapping(table.Type);
        var columns=map.Columns.Select(column=>column.Name).ToHashSet(StringComparer.Ordinal);
        foreach(var json in new[]{e.OldJson,e.NewJson})
        {
            if(json is null)continue;
            try
            {
                using var doc=JsonDocument.Parse(json);
                if(doc.RootElement.ValueKind!=JsonValueKind.Object || !doc.RootElement.TryGetProperty(map.PK!.Name,out _))
                    throw new JsonException();
                var seen=new HashSet<string>(StringComparer.Ordinal);
                foreach(var field in doc.RootElement.EnumerateObject())
                    if(!columns.Contains(field.Name) || !seen.Add(field.Name) || field.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                        throw new JsonException();
            }
            catch(JsonException ex){throw new InvalidDataException("تحتوي عملية الأرشيف حقولًا غير معتمدة؛ بقيت داخل التطبيق.",ex);}
        }
    }

    public static async Task FlushAsync(SQLiteAsyncConnection db,CancellationToken token=default)
    {
        if(!Enabled)return;
        await ExportGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if(!Enabled)return;
            var batch=new List<ArchiveEvent>();
            await db.RunInTransactionAsync(c=>{
                batch=c.Query<ArchiveEvent>("SELECT * FROM ArchiveEvents ORDER BY rowid LIMIT 200");
                foreach(var e in batch)ValidateEvent(c,e);
            });
            await WriteAsync("README.txt","text/plain","",Encoding.UTF8.GetBytes(
                "أرشيف محاسبة المزرعة — ملفات العمليات والفواتير بصيغة HTML، ونسخ الفواتير والتقارير المولدة بصيغة PDF. الأرشيف ليس قاعدة استعادة. احتفظ بنسخة احتياطية مستقلة. يحتوي بيانات مالية وشخصية؛ احمِ الوصول إليه."),token);
            var invoiceIds=new HashSet<long>();
            foreach(var e in batch)
            {
                token.ThrowIfCancellationRequested();
                var stamp=e.OccurredUtc.Replace(":","").Replace(".","").Replace("-","");
                var bytes=Encoding.UTF8.GetBytes(Render(e));
                var hash=Convert.ToHexString(SHA256.HashData(bytes)).Substring(0,16);
                var filename=stamp+"-"+e.TableName+"-"+e.EventId+"-"+hash+".html";
                await WriteAsync(filename,"text/html","Operations/",bytes,token);
                foreach(var id in InvoiceIds(e))invoiceIds.Add(id);
            }
            foreach(var id in invoiceIds)
            {
                var html=await InvoiceHtmlAsync(db,id);
                if(html is null)continue;
                var bytes=Encoding.UTF8.GetBytes(html);
                var hash=Convert.ToHexString(SHA256.HashData(bytes)).Substring(0,16);
                await WriteAsync("Invoice-"+id+"-"+hash+".html","text/html","Invoices/",bytes,token);
            }
            // Mark the batch delivered only after both event files and invoice copies succeed.
            await db.RunInTransactionAsync(c=>{
                token.ThrowIfCancellationRequested();
                foreach(var e in batch)c.Execute("DELETE FROM ArchiveEvents WHERE EventId=?",e.EventId);
                token.ThrowIfCancellationRequested();
            });
            foreach(var file in Directory.EnumerateFiles(FileSystem.CacheDirectory,"*.pdf",SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                var name=Path.GetFileName(file);
                if(!new[]{"Invoice-","Invoices-","Cultivation-","Analytical-","Journal-"}.Any(p=>name.StartsWith(p,StringComparison.Ordinal)))continue;
                var info=new FileInfo(file);var signature=(info.Length,info.LastWriteTimeUtc.Ticks);
                if(SeenPdf.TryGetValue(file,out var seen)&&seen==signature)continue;
                var bytes=await File.ReadAllBytesAsync(file,token);
                if(bytes.Length<10||!Encoding.ASCII.GetString(bytes,0,5).Equals("%PDF-")||
                    !Encoding.ASCII.GetString(bytes,Math.Max(0,bytes.Length-1024),Math.Min(1024,bytes.Length)).Contains("%%EOF"))continue;
                var hash=Convert.ToHexString(SHA256.HashData(bytes)).Substring(0,16);
                var safe=new string(Path.GetFileNameWithoutExtension(name).Select(ch=>char.IsLetterOrDigit(ch)||ch=='-'||ch=='_'?ch:'_').Take(100).ToArray());
                await WriteAsync(safe+"-"+hash+".pdf","application/pdf","PDF/",bytes,token);
                SeenPdf[file]=signature;
            }
            LastError="";LastSuccess=DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
        }
        catch(OperationCanceledException) when(!Enabled){LastError="";}
        catch(Exception ex){LastError=ex.Message;throw;}
        finally{ExportGate.Release();}
    }
    private static IEnumerable<long> InvoiceIds(ArchiveEvent e)
    {
        var key=e.TableName switch{"SalesInvoices"=>"Id","SalesInvoiceItems" or "InvoiceExpenses"=>"InvoiceId","CustomerPayments"=>"SalesInvoiceId",_=>""};
        if(key.Length==0)yield break;
        foreach(var json in new[]{e.OldJson,e.NewJson}){
            if(json is null)continue;
            using var doc=JsonDocument.Parse(json);
            if(doc.RootElement.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var id)&&id>0)yield return id;
        }
    }
    private static async Task<string?> InvoiceHtmlAsync(SQLiteAsyncConnection db,long id)
    {
        string? html=null;
        await db.RunInTransactionAsync(c=>{
            var i=c.Find<SalesInvoice>(id);
            if(i is null)return;
            var farm=c.Find<Farm>(i.FarmId);
            var customer=i.CustomerId.HasValue?c.Find<Customer>(i.CustomerId.Value):null;
            var items=c.Table<SalesInvoiceItem>().Where(x=>x.InvoiceId==id&&!x.IsDeleted).ToList();
            var expenses=c.Table<InvoiceExpense>().Where(x=>x.InvoiceId==id&&!x.IsDeleted).ToList();
            var payments=c.Table<CustomerPayment>().Where(x=>x.SalesInvoiceId==id&&!x.IsDeleted).ToList().OrderBy(x=>x.PaymentDate).ThenBy(x=>x.Id).ToArray();
            var b=new StringBuilder("<!doctype html><html dir='rtl' lang='ar'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>عواد سوفت — نسخة فاتورة</title><style>body{font:16px sans-serif;margin:20px;color:#202329}table{width:100%;border-collapse:collapse}th,td{border:1px solid #ddd;padding:8px;text-align:right;overflow-wrap:anywhere}th{background:#f5f1e7}h1{border-bottom:3px solid #bd984e;padding-bottom:12px}h2{color:#806126}</style>");
            string money(decimal a)=>H(ArabicNumbers.Money(a));
            void row(string label,string value)=>b.Append("<tr><th>").Append(H(label)).Append("</th><td>").Append(value).Append("</td></tr>");
            b.Append("<h1>عواد سوفت — Awad Soft · نسخة أرشيفية من فاتورة البيع</h1><p>لقطة للبيانات عند التصدير؛ ليست كشف تصفية شراكة أو سند قبض.</p><table>");
            row("رقم الفاتورة",H(i.InvoiceNumber));row("المزرعة",H(farm?.Name));
            row("العميل",H(customer?.Name??i.BuyerName));row("تاريخ البيع",H(i.InvoiceDate.ToString("yyyy/MM/dd")));
            row("هاتف العميل",H(customer?.Phone??i.BuyerPhone));row("تاريخ الاستحقاق",H(i.PaymentDueDate?.ToString("yyyy/MM/dd")??"—"));
            row("حالة المستند",i.IsDeleted?"محذوف":i.Status==InvoiceStatus.Posted?"مرحلة":i.Status==InvoiceStatus.Draft?"مسودة":"ملغاة");
            b.Append("</table><h2>الأصناف</h2><table><tr><th>الصنف</th><th>الكمية</th><th>السعر</th><th>الإجمالي</th></tr>");
            foreach(var item in items)b.Append("<tr><td>").Append(H(c.Find<QatType>(item.QatTypeId)?.Name)).Append("</td><td>").Append(H(ArabicNumbers.Count(item.Quantity))).Append("</td><td>").Append(money(item.UnitPrice)).Append("</td><td>").Append(money(item.TotalPrice)).Append("</td></tr>");
            b.Append("</table><h2>المصروفات التشغيلية</h2><table>");
            foreach(var e in expenses)row((c.Find<DailyExpenseType>(e.ExpenseTypeId)?.Name??"")+" — "+e.Notes,money(e.Amount));
            b.Append("</table><h2>الملخص المالي والتحصيل</h2><table>");
            row("إجمالي إيرادات المبيعات",money(i.GrossAmount));row("المصروفات",money(i.TotalExpenses));row("الزكاة",money(i.ZakatAmount));
            row("أساس الزكاة",ArabicNumbers.BasisLabel(i.ZakatAfterExpenses));row("النسبة",ArabicNumbers.Percent(i.ZakatPercent));
            row("صافي العائد قبل استرداد الخسائر",money(i.GrossAmount-i.TotalExpenses-i.ZakatAmount));
            row("المبلغ المحصل",money(i.AmountPaid));row("الذمم المدينة",money(i.AmountDue));
            row("حالة الزكاة",i.ZakatStatus==ZakatPaymentStatus.Paid?"مسددة":i.ZakatStatus==ZakatPaymentStatus.NotApplicable?"غير مستحقة":"بانتظار السداد");
            if(i.ZakatPaidAt.HasValue)row("تاريخ سداد الزكاة",H(i.ZakatPaidAt.Value.ToString("yyyy/MM/dd")+" — "+i.ZakatPaymentReference));
            b.Append("</table><h2>دفعات العميل المرتبطة</h2><table>");
            row("التحصيل المثبت عند إنشاء الفاتورة",money(i.AmountPaid-payments.Sum(payment=>payment.Amount)));
            foreach(var pay in payments)row(pay.PaymentDate.ToString("yyyy/MM/dd")+" — "+pay.ReferenceNumber,money(pay.Amount));
            b.Append("</table><h2>الملاحظات</h2><p>").Append(H(i.Notes)).Append("</p></html>");html=b.ToString();
        });
        return html;
    }
    private static string H(string? s)=>WebUtility.HtmlEncode(s??"");
    private static string Render(ArchiveEvent e)
    {
        var label=Tables.TryGetValue(e.TableName,out var table)?table.Label:e.TableName;
        var action=e.ActionName switch{"INSERT"=>"إضافة","UPDATE"=>"تعديل","DELETE"=>"حذف","SNAPSHOT"=>"رصيد البيانات عند تفعيل السجل",_=>e.ActionName};
        string Section(string title,string? json)
        {
            if(json is null)return "";
            using var doc=JsonDocument.Parse(json);
            var b=new StringBuilder("<h2>"+title+"</h2><table>");
            foreach(var field in doc.RootElement.EnumerateObject())
                b.Append("<tr><th>").Append(H(field.Name)).Append("</th><td>").Append(H(field.Value.ToString())).Append("</td></tr>");
            return b.Append("</table>").ToString();
        }
        return "<!doctype html><html lang='ar' dir='rtl'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>"+
            "<title>عواد سوفت — سجل العملية</title><style>body{font:16px sans-serif;margin:20px;color:#202329}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ddd;padding:9px;text-align:right;overflow-wrap:anywhere}th{background:#f2eee4}h1{border-bottom:3px solid #bd984e;padding-bottom:12px}</style>"+
            "<header>عواد سوفت — Awad Soft</header><h1>"+H(label)+" — "+H(action)+"</h1><p>معرف العملية: "+H(e.EventId)+"</p><p>التاريخ (UTC): "+H(e.OccurredUtc)+"</p>"+
            Section("البيانات السابقة",e.OldJson)+Section("البيانات بعد العملية",e.NewJson)+"</html>";
    }
    private static async Task WriteAsync(string name,string mime,string subfolder,byte[] bytes,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(!Enabled)throw new OperationCanceledException();
#if ANDROID
        if(!OperatingSystem.IsAndroidVersionAtLeast(29))throw new PlatformNotSupportedException("يتطلب الأرشيف العام Android 10 أو أحدث.");
        var resolver=Android.App.Application.Context.ContentResolver!;
        var collection=MediaStore.Downloads.ExternalContentUri!;
        var relative=Folder+subfolder;
        using(var cursor=resolver.Query(collection,new[]{"_id","is_pending"},"_display_name=? AND relative_path=?",new[]{name,relative},null))
        {
            if(cursor is not null&&cursor.MoveToFirst()){
                var stale=ContentUris.WithAppendedId(collection,cursor.GetLong(0));
                if(cursor.GetInt(1)==0)
                {
                    using var existing=resolver.OpenInputStream(stale)??throw new IOException("تعذر التحقق من ملف الأرشيف الموجود.");
                    var savedHash=await SHA256.HashDataAsync(existing,token);
                    if(CryptographicOperations.FixedTimeEquals(savedHash,SHA256.HashData(bytes)))return;
                    throw new IOException("تغيّر ملف الأرشيف الموجود. انقله من مجلد الأرشيف ثم أعد التصدير؛ بقيت العملية محفوظة داخل التطبيق.");
                }
                resolver.Delete(stale,null,null);
            }
        }
        using var values=new ContentValues();
        values.Put("_display_name",name);values.Put("mime_type",mime);values.Put("relative_path",relative);values.Put("is_pending",1);
        var uri=resolver.Insert(collection,values)??throw new IOException("تعذر إنشاء ملف الأرشيف.");
        try{
            using(var stream=resolver.OpenOutputStream(uri,"w")??throw new IOException("تعذر فتح الملف.")){await stream.WriteAsync(bytes,token);await stream.FlushAsync(token);}
            token.ThrowIfCancellationRequested();
            if(!Enabled)throw new OperationCanceledException();
            using var done=new ContentValues();done.Put("is_pending",0);
            if(resolver.Update(uri,done,null,null)!=1)throw new IOException("تعذر إتاحة الملف.");
        }catch{resolver.Delete(uri,null,null);throw;}
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException();
#endif
    }
}
