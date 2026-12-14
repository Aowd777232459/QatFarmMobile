using System.Net;
using System.Text;
using System.Text.Json;
using System.Globalization;
using QatFarm.Mobile.Data;
using SQLite;

namespace QatFarm.Mobile.Services;

public static partial class LocalArchive
{
    // This parser only accepts the two old Operation templates. No HTML supplied
    // by a user ever reaches the WebView. All values become plain text first.
    internal static ArchiveEvent ReadLegacy(string html)
    {
        if(html.Length>1024*1024 || !html.StartsWith("<!doctype html><html lang='ar' dir='rtl'>",StringComparison.Ordinal))
            throw Invalid();
        static InvalidDataException Invalid()=>new("اختر ملفات سجل العمليات HTML الأصلية من مجلد Operations.");
        int cursor=html.IndexOf("</style>",StringComparison.Ordinal);
        if(cursor<0)throw Invalid();
        cursor+="</style>".Length;
        bool Accept(string text)
        {
            if(!html.AsSpan(cursor).StartsWith(text,StringComparison.Ordinal))return false;
            cursor+=text.Length;
            return true;
        }
        void Need(string text){if(!Accept(text))throw Invalid();}
        string Text(string end)
        {
            int stop=html.IndexOf('<',cursor);
            if(stop<0)throw Invalid();
            var value=WebUtility.HtmlDecode(html[cursor..stop]);
            cursor=stop;
            Need(end);
            return value;
        }
        Accept("<header>عواد سوفت — Awad Soft</header>");
        Need("<h1>");
        var header=Text("</h1>").Split(" — ");
        if(header.Length!=2)throw Invalid();
        var table=Tables.FirstOrDefault(t=>t.Value.Label==header[0]);
        if(table.Key==null)throw Invalid();
        var action=header[1] switch
        {
            "إضافة"=>"INSERT","تعديل"=>"UPDATE","حذف"=>"DELETE",
            "رصيد البيانات عند تفعيل السجل"=>"SNAPSHOT",_=>throw Invalid()
        };
        Need("<p>معرف العملية: ");
        var id=Text("</p>");
        Need("<p>التاريخ (UTC): ");
        var stamp=Text("</p>");
        string? Part(string heading)
        {
            if(!Accept("<h2>"+heading+"</h2><table>"))return null;
            var values=new Dictionary<string,object?>();
            while(Accept("<tr><th>"))
            {
                var key=Text("</th><td>");
                var raw=Text("</td></tr>");
                var prop=table.Value.Type.GetProperty(key)??throw Invalid();
                var type=Nullable.GetUnderlyingType(prop.PropertyType)??prop.PropertyType;
                object? value=raw;
                if(type!=typeof(string))
                {
                    if(raw.Length==0 && Nullable.GetUnderlyingType(prop.PropertyType)!=null)value=null;
                    else if(type==typeof(decimal) && decimal.TryParse(raw,NumberStyles.Float,CultureInfo.InvariantCulture,out var money))value=money;
                    else if(long.TryParse(raw,NumberStyles.Integer,CultureInfo.InvariantCulture,out long number))
                    {
                        if(type==typeof(DateTime) && (number<=0 || number>DateTime.MaxValue.Ticks))throw Invalid();
                        if(type==typeof(bool) && number is not (0 or 1))throw Invalid();
                        value=number;
                    }
                    else throw Invalid();
                }
                if(!values.TryAdd(key,value))throw Invalid();
            }
            Need("</table>");
            return JsonSerializer.Serialize(values);
        }
        var row=new ArchiveEvent{EventId=id,OccurredUtc=stamp,TableName=table.Key,ActionName=action,
            OldJson=Part("البيانات السابقة"),NewJson=Part("البيانات بعد العملية"),Imported=1};
        Need("</html>");
        if(!string.IsNullOrWhiteSpace(html[cursor..]))throw Invalid();
        return row;
    }

    public static async Task<(int Added,DateTime Latest)> ImportLegacyAsync(MobileDb store,AppSession session,IReadOnlyList<string> files)
    {
        if(!session.IsAdmin)throw new UnauthorizedAccessException();
        if(files.Count is <1 or >250)throw new InvalidDataException("اختر من ملف واحد إلى 250 ملفًا في الدفعة.");
        var records=await Task.Run(()=>files.Select(ReadLegacy).ToArray());
        var inserted=0;
        await store.WriteAsync(c=>{
            session.RequireAdministrator(c);
            foreach(var row in records)
            {
                ValidateEvent(c,row);
                var matches=c.Query<ArchiveEvent>("SELECT * FROM ArchiveEvents WHERE EventId=?",row.EventId);
                if(matches.Count!=0)
                {
                    var saved=matches.Single();
                    if(saved.TableName!=row.TableName || saved.ActionName!=row.ActionName || saved.OccurredUtc!=row.OccurredUtc ||
                       saved.Imported!=0 && (saved.NewJson!=row.NewJson || saved.OldJson!=row.OldJson))
                        throw new InvalidDataException("هناك سجل مختلف بالمرجع نفسه. لم تُستورد الدفعة.");
                    continue;
                }
                inserted+=c.Execute("INSERT INTO ArchiveEvents(EventId,TableName,ActionName,OccurredUtc,OldJson,NewJson,Imported) VALUES (?,?,?,?,?,?,1)",
                    row.EventId,row.TableName,row.ActionName,row.OccurredUtc,row.OldJson,row.NewJson);
            }
        });
        return (inserted,records.Max(LocalTime).Date);
    }
}
