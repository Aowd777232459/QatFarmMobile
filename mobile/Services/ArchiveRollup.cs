using System.Text;
using System.Security.Cryptography;
using SQLite;

namespace QatFarm.Mobile.Services;

public static partial class LocalArchive
{
    // Capture a bounded set of pending IDs under one transaction. A sale written
    // while files are being published stays pending for the next pass.
    internal static async Task PublishReportsAsync(SQLiteAsyncConnection db,
        Func<string,string,string,byte[],CancellationToken,Task> publish,
        Func<string,string,string,CancellationToken,Task> retire,CancellationToken token)
    {
        List<ArchiveEvent> batch=[];
        await db.RunInTransactionAsync(c=>{
            batch=c.Query<ArchiveEvent>("SELECT * FROM ArchiveEvents WHERE Published=0 ORDER BY OccurredUtc,rowid LIMIT 500");
            foreach(var row in batch)ValidateEvent(c,row);
        });
        if(batch.Count==0)return;
        var dates=batch.Select(x=>LocalTime(x).Date).Distinct().ToArray();
        var periods=dates.Select(d=>(Day:d,Month:false))
            .Concat(dates.Select(d=>(Day:new DateTime(d.Year,d.Month,1),Month:true)).Distinct());
        foreach(var period in periods)
        {
            token.ThrowIfCancellationRequested();
            ArchiveReport report=null!;
            await db.RunInTransactionAsync(c=>report=ReadReport(c,period.Day,period.Month));
            var folder=period.Month?"Monthly/":"Daily/";
            var bytes=Encoding.UTF8.GetBytes(ArchiveHtml.Render(report));
            var digest=Convert.ToHexString(SHA256.HashData(bytes));
            string Name(string hash)=>"Awad-"+report.Code+"-"+hash[..12]+".html";
            var prior=await db.ExecuteScalarAsync<string?>("SELECT Digest FROM ArchiveReports WHERE Period=?",report.Code);
            await publish(Name(digest),"text/html",folder,bytes,token);
            // Replace only a previous, byte-identical app-generated edition.
            // The new document is visible before the old edition can be retired.
            if(prior is {Length:64} && prior!=digest && prior.All(Uri.IsHexDigit))
                await retire(Name(prior),folder,prior,token);
            await db.ExecuteAsync("INSERT OR REPLACE INTO ArchiveReports(Period,Digest) VALUES (?,?)",report.Code,digest);
        }
        foreach(var id in batch.Where(e=>e.Imported==0).SelectMany(InvoiceIds).Distinct())
        {
            token.ThrowIfCancellationRequested();
            var html=await InvoiceHtmlAsync(db,id);
            if(html==null)continue;
            var bytes=Encoding.UTF8.GetBytes(html);
            var hash=Convert.ToHexString(SHA256.HashData(bytes))[..16];
            await publish($"Invoice-{id}-{hash}.html","text/html","Invoices/",bytes,token);
        }
        await db.RunInTransactionAsync(c=>{
            foreach(var e in batch)
            {
                token.ThrowIfCancellationRequested();
                c.Execute("UPDATE ArchiveEvents SET Published=1 WHERE EventId=?",e.EventId);
            }
            token.ThrowIfCancellationRequested();
        });
    }
}
