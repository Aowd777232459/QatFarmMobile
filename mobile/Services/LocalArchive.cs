using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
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
    private static string PdfOutbox=>Path.Combine(FileSystem.AppDataDirectory,"ArchivePdfOutbox");
    public static bool Enabled { get=>Preferences.Default.Get(EnabledKey,false); set=>Preferences.Default.Set(EnabledKey,value); }
    public static string LastError { get; private set; }="";
    public static string LastSuccess { get; private set; }="";
    // Never export user credentials, settings/tokens, or generic audit JSON.
    private static readonly Dictionary<string,string> Tables=new()
    {
        ["Farms"]="المزارع",["Customers"]="العملاء",["Creditors"]="الدائنون",
        ["CultivationExpenseTypes"]="أنواع مصروفات التربية",["CultivationExpenses"]="خسائر التربية",
        ["CultivationDebtPayments"]="سداد ديون التربية",["QatTypes"]="الأصناف",
        ["DailyExpenseTypes"]="أنواع مصروفات البيع",["SalesInvoices"]="فواتير المبيعات",
        ["SalesInvoiceItems"]="بنود الفاتورة",["InvoiceExpenses"]="مصروفات الفاتورة",
        ["CustomerPayments"]="سندات التحصيل",["LedgerVouchers"]="القيود المحاسبية",
        ["FarmSettlementPolicies"]="إعدادات التصفية",["FarmPartnerMovements"]="الحساب الجاري والتطوير"
    };
    private static string Q(string s)=>"\""+s.Replace("\"","\"\"")+"\"";
    private static string L(string s)=>"'"+s.Replace("'","''")+"'";
    public static async Task InstallAsync(SQLiteAsyncConnection db)
    {
        // All identifiers come from a fixed allow-list and the local table schema.
        await db.RunInTransactionAsync(c=>{
            c.Execute("CREATE TABLE IF NOT EXISTS ArchiveEvents (EventId TEXT PRIMARY KEY,TableName TEXT NOT NULL,ActionName TEXT NOT NULL,OccurredUtc TEXT NOT NULL,OldJson TEXT,NewJson TEXT)");
            c.Execute("CREATE TABLE IF NOT EXISTS ArchiveSeeded (TableName TEXT PRIMARY KEY)");
            foreach(var table in Tables.Keys)
            {
                if(c.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?",table)==0)continue;
                var cols=c.GetTableInfo(table).Select(x=>x.Name).ToList();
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
        });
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
    public static async Task FlushAsync(SQLiteAsyncConnection db,CancellationToken token=default)
    {
        if(!Enabled)return;
        await ExportGate.WaitAsync(token);
        try
        {
            await WriteAsync("README.txt","text/plain","",Encoding.UTF8.GetBytes(
                "أرشيف محاسبة المزرعة — ملفات العمليات والفواتير بصيغة HTML، ونسخ الفواتير والتقارير المولدة بصيغة PDF. الأرشيف ليس قاعدة استعادة. احتفظ بنسخة احتياطية مستقلة. يحتوي بيانات مالية وشخصية؛ احمِ الوصول إليه."));
            var batch=await db.QueryAsync<ArchiveEvent>("SELECT * FROM ArchiveEvents ORDER BY rowid LIMIT 200");
            var invoiceIds=new HashSet<long>();
            foreach(var e in batch)
            {
                token.ThrowIfCancellationRequested();
                var stamp=e.OccurredUtc.Replace(":","").Replace(".","").Replace("-","");
                var filename=stamp+"-"+e.TableName+"-"+e.EventId+".html";
                await WriteAsync(filename,"text/html","Operations/",Encoding.UTF8.GetBytes(Render(e)));
                foreach(var id in InvoiceIds(e))invoiceIds.Add(id);
            }
            foreach(var id in invoiceIds)
            {
                var html=await InvoiceHtmlAsync(db,id);
                if(html is null)continue;
                var bytes=Encoding.UTF8.GetBytes(html);
                var hash=Convert.ToHexString(SHA256.HashData(bytes)).Substring(0,16);
                await WriteAsync("Invoice-"+id+"-"+hash+".html","text/html","Invoices/",bytes);
            }
            // Mark the batch delivered only after both event files and invoice copies succeed.
            foreach(var e in batch)await db.ExecuteAsync("DELETE FROM ArchiveEvents WHERE EventId=?",e.EventId);
            // Generated PDFs are staged in durable private storage before
            // sharing, so Android clearing the cache or killing the process
            // cannot discard exports that are still waiting for Downloads.
            if(Directory.Exists(PdfOutbox))
            {
                foreach(var file in Directory.EnumerateFiles(PdfOutbox,"*.pdf"))
                {
                    token.ThrowIfCancellationRequested();
                    var bytes=await ReadPdfAsync(file,token);
                    if(bytes is null)throw new InvalidDataException("ملف PDF مؤرشف غير صالح: "+Path.GetFileName(file));
                    await WriteAsync(Path.GetFileName(file),"application/pdf","PDF/",bytes);
                    File.Delete(file);
                }
            }
            foreach(var file in Directory.EnumerateFiles(FileSystem.CacheDirectory,"*.pdf",SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                var name=Path.GetFileName(file);
                if(!new[]{"Invoice-","Invoices-","Cultivation-","Analytical-"}.Any(p=>name.StartsWith(p,StringComparison.Ordinal)))continue;
                var info=new FileInfo(file);var signature=(info.Length,info.LastWriteTimeUtc.Ticks);
                if(SeenPdf.TryGetValue(file,out var seen)&&seen==signature)continue;
                var bytes=await ReadPdfAsync(file,token);
                if(bytes is null)continue;
                await WriteAsync(ArchivePdfName(file,bytes),"application/pdf","PDF/",bytes);
                SeenPdf[file]=signature;
            }
            LastError="";LastSuccess=DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
        }
        catch(Exception ex){LastError=ex.Message;throw;}
        finally{ExportGate.Release();}
    }
    public static async Task StagePdfAsync(string path)
    {
        if(!Enabled)return;
        var bytes=await ReadPdfAsync(path,CancellationToken.None)
            ??throw new InvalidDataException("تعذر أرشفة PDF لأن الملف غير مكتمل.");
        Directory.CreateDirectory(PdfOutbox);
        var output=Path.Combine(PdfOutbox,ArchivePdfName(path,bytes));
        var staged=output+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            await using(var stream=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true))
            {
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
                stream.Flush(flushToDisk:true);
            }
            File.Move(staged,output,true);
        }
        finally { if(File.Exists(staged))File.Delete(staged); }
    }

    private static async Task<byte[]?> ReadPdfAsync(string path,CancellationToken token)
    {
        var bytes=await File.ReadAllBytesAsync(path,token);
        return bytes.Length>=10 && bytes.AsSpan(0,5).SequenceEqual("%PDF-"u8) &&
            Encoding.ASCII.GetString(bytes,Math.Max(0,bytes.Length-1024),Math.Min(1024,bytes.Length)).Contains("%%EOF",StringComparison.Ordinal)
                ?bytes:null;
    }

    private static string ArchivePdfName(string path,byte[] bytes)
    {
        var hash=Convert.ToHexString(SHA256.HashData(bytes))[..16];
        var name=Path.GetFileNameWithoutExtension(path);
        var safe=new string(name.Select(ch=>char.IsLetterOrDigit(ch)||ch=='-'||ch=='_'?ch:'_').Take(100).ToArray());
        return safe+"-"+hash+".pdf";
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
            var payments=c.Table<CustomerPayment>().Where(x=>x.SalesInvoiceId==id&&!x.IsDeleted).ToList();
            var b=new StringBuilder("<!doctype html><html dir='rtl' lang='ar'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>نسخة فاتورة</title><style>body{font:16px sans-serif;margin:20px;color:#344952}table{width:100%;border-collapse:collapse}th,td{border:1px solid #ddd;padding:8px;text-align:right}h2{color:#806126}</style>");
            string money(decimal a)=>H(a.ToString("N2")+" — "+FarmSettlement.Words(a));
            void row(string label,string value)=>b.Append("<tr><th>").Append(H(label)).Append("</th><td>").Append(value).Append("</td></tr>");
            b.Append("<h1>نسخة أرشيفية من فاتورة البيع</h1><p>لقطة للبيانات عند التصدير؛ ليست كشف تصفية شراكة أو سند قبض.</p><table>");
            row("رقم الفاتورة",H(i.InvoiceNumber));row("المزرعة",H(farm?.Name));
            row("العميل",H(customer?.Name??i.BuyerName));row("تاريخ البيع",H(i.InvoiceDate.ToString("yyyy/MM/dd")));
            row("حالة المستند",i.IsDeleted?"محذوف":i.Status==InvoiceStatus.Posted?"مرحلة":i.Status==InvoiceStatus.Draft?"مسودة":"ملغاة");
            b.Append("</table><h2>الأصناف</h2><table><tr><th>الصنف</th><th>الكمية</th><th>السعر</th><th>الإجمالي</th></tr>");
            foreach(var item in items)b.Append("<tr><td>").Append(H(c.Find<QatType>(item.QatTypeId)?.Name)).Append("</td><td>").Append(H(item.Quantity+" — "+FarmSettlement.IntegerWords(item.Quantity))).Append("</td><td>").Append(money(item.UnitPrice)).Append("</td><td>").Append(money(item.TotalPrice)).Append("</td></tr>");
            b.Append("</table><h2>المصروفات التشغيلية</h2><table>");
            foreach(var e in expenses)row((c.Find<DailyExpenseType>(e.ExpenseTypeId)?.Name??"")+" — "+e.Notes,money(e.Amount));
            b.Append("</table><h2>الملخص المالي والتحصيل</h2><table>");
            row("إجمالي إيرادات المبيعات",money(i.GrossAmount));row("المصروفات",money(i.TotalExpenses));row("الزكاة",money(i.ZakatAmount));
            row("صافي العائد قبل استرداد الخسائر",money(i.GrossAmount-i.TotalExpenses-i.ZakatAmount));
            row("المبلغ المحصل",money(i.AmountPaid));row("الذمم المدينة",money(i.AmountDue));
            b.Append("</table><h2>دفعات العميل المرتبطة</h2><table>");
            foreach(var pay in payments)row(pay.PaymentDate.ToString("yyyy/MM/dd")+" — "+pay.ReferenceNumber,money(pay.Amount));
            b.Append("</table></html>");html=b.ToString();
        });
        return html;
    }
    private static string H(string? s)=>WebUtility.HtmlEncode(s??"");
    private static readonly IReadOnlyDictionary<string,string> FieldLabels=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Id"]="المعرف",["Name"]="الاسم",["OwnerName"]="المالك",["Phone"]="الهاتف",["Location"]="الموقع",
        ["Notes"]="ملاحظات",["CreatedAt"]="وقت الإنشاء",["UpdatedAt"]="وقت آخر تعديل",["IsDeleted"]="محذوف",
        ["FarmId"]="معرف المزرعة",["CustomerId"]="معرف العميل",["CreditorId"]="معرف الدائن",
        ["InvoiceId"]="معرف الفاتورة",["SalesInvoiceId"]="معرف فاتورة البيع",["InvoiceNumber"]="رقم الفاتورة",
        ["InvoiceDate"]="تاريخ الفاتورة",["ExpenseDate"]="تاريخ المصروف",["PaymentDate"]="تاريخ السداد",
        ["PaymentDueDate"]="تاريخ استحقاق الدفع",["BuyerName"]="اسم المشتري",["BuyerPhone"]="هاتف المشتري",
        ["IsActive"]="نشط",["Amount"]="المبلغ",["AmountPaid"]="المحصل",["AmountDue"]="المتبقي",
        ["GrossAmount"]="إجمالي البيع",["NetAmount"]="الصافي",["TotalExpenses"]="إجمالي المصروفات",
        ["ZakatPercent"]="نسبة الزكاة",["ZakatAmount"]="مبلغ الزكاة",["ZakatStatus"]="حالة الزكاة",
        ["ZakatPaidAt"]="تاريخ سداد الزكاة",["ReferenceNumber"]="رقم المرجع",["Quantity"]="الكمية",
        ["UnitPrice"]="سعر الوحدة",["TotalPrice"]="الإجمالي",["QatTypeId"]="معرف الصنف",
        ["ExpenseTypeId"]="معرف نوع المصروف",["Status"]="الحالة",["OpeningBalance"]="الرصيد الافتتاحي",
        ["Debit"]="مدين",["Credit"]="دائن",["Cents"]="المبلغ بأجزاء المئة",["PaidAmount"]="المدفوع",
        ["PaymentMethod"]="طريقة الدفع"
    };
    private static readonly HashSet<string> AmountFields=new(StringComparer.OrdinalIgnoreCase)
    {
        "Amount","AmountPaid","AmountDue","GrossAmount","NetAmount","TotalExpenses","ZakatAmount",
        "UnitPrice","TotalPrice","OpeningBalance","PaidAmount"
    };
    private static string FormatField(JsonProperty field)
    {
        var v=field.Value;
        if(v.ValueKind==JsonValueKind.Null)return "—";
        if(v.ValueKind==JsonValueKind.Number)
        {
            if(AmountFields.Contains(field.Name)&&v.TryGetDecimal(out var money))
                return money.ToString("N2")+" — "+FarmSettlement.Words(money);
            if(field.Name=="Quantity"&&v.TryGetInt32(out var units))
                return units+" — "+FarmSettlement.IntegerWords(units);
            if(field.Name.EndsWith("Date",StringComparison.Ordinal)||field.Name.EndsWith("At",StringComparison.Ordinal))
                if(v.TryGetInt64(out var ticks)&&ticks>=DateTime.MinValue.Ticks&&ticks<=DateTime.MaxValue.Ticks)
                    return new DateTime(ticks).ToString("yyyy/MM/dd HH:mm");
            if(field.Name is "IsDeleted" or "IsActive")return v.GetInt32()==0?"لا":"نعم";
        }
        return v.ToString();
    }
    private static string Render(ArchiveEvent e)
    {
        var label=Tables.GetValueOrDefault(e.TableName,e.TableName);
        var action=e.ActionName switch{"INSERT"=>"إضافة","UPDATE"=>"تعديل","DELETE"=>"حذف","SNAPSHOT"=>"رصيد البيانات عند تفعيل السجل",_=>e.ActionName};
        string Section(string title,string? json)
        {
            if(json is null)return "";
            using var doc=JsonDocument.Parse(json);
            var b=new StringBuilder("<h2>"+title+"</h2><table>");
            foreach(var field in doc.RootElement.EnumerateObject())
                b.Append("<tr><th>").Append(H(FieldLabels.GetValueOrDefault(field.Name,field.Name))).Append("</th><td>").Append(H(FormatField(field))).Append("</td></tr>");
            return b.Append("</table>").ToString();
        }
        return "<!doctype html><html lang='ar' dir='rtl'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>"+
            "<title>سجل العملية</title><style>body{font:16px sans-serif;margin:20px;color:#344952}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ddd;padding:9px;text-align:right;overflow-wrap:anywhere}th{background:#f2eee4}</style>"+
            "<h1>"+H(label)+" — "+H(action)+"</h1><p>معرف العملية: "+H(e.EventId)+"</p><p>التاريخ (UTC): "+H(e.OccurredUtc)+"</p>"+
            Section("البيانات السابقة",e.OldJson)+Section("البيانات بعد العملية",e.NewJson)+"</html>";
    }
    private static async Task WriteAsync(string name,string mime,string subfolder,byte[] bytes)
    {
#if ANDROID
        if(!OperatingSystem.IsAndroidVersionAtLeast(29))throw new PlatformNotSupportedException("يتطلب الأرشيف العام Android 10 أو أحدث.");
        var resolver=Android.App.Application.Context.ContentResolver!;
        var collection=MediaStore.Downloads.ExternalContentUri!;
        var relative=Folder+subfolder;
        using(var cursor=resolver.Query(collection,new[]{"_id","is_pending"},"_display_name=? AND relative_path=?",new[]{name,relative},null))
        {
            if(cursor is not null&&cursor.MoveToFirst()){
                if(cursor.GetInt(1)==0)return;
                var stale=ContentUris.WithAppendedId(collection,cursor.GetLong(0));
                resolver.Delete(stale,null,null);
            }
        }
        using var values=new ContentValues();
        values.Put("_display_name",name);values.Put("mime_type",mime);values.Put("relative_path",relative);values.Put("is_pending",1);
        var uri=resolver.Insert(collection,values)??throw new IOException("تعذر إنشاء ملف الأرشيف.");
        try{
            using(var stream=resolver.OpenOutputStream(uri,"w")??throw new IOException("تعذر فتح الملف.")){await stream.WriteAsync(bytes);await stream.FlushAsync();}
            using var done=new ContentValues();done.Put("is_pending",0);
            if(resolver.Update(uri,done,null,null)!=1)throw new IOException("تعذر إتاحة الملف.");
        }catch{resolver.Delete(uri,null,null);throw;}
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException();
#endif
    }
}
