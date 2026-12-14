using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Services;
using QatFarm.Mobile.Models;
using System.Security.Cryptography;
using System.Text;
using SQLite;

internal static class ArchiveChecks
{
    static void Check(bool condition,string reason)
    {
        if(!condition)throw new Exception("Archive: "+reason);
    }
    static string Document(string name, string id, string stamp)=>"""
        <!doctype html><html lang='ar' dir='rtl'><style></style><header>عواد سوفت — Awad Soft</header><h1>أنواع مصروفات التربية — رصيد البيانات عند تفعيل السجل</h1>
        """.Trim()+$"<p>معرف العملية: {id}</p><p>التاريخ (UTC): {stamp}</p><h2>البيانات بعد العملية</h2><table>"+
        $"<tr><th>Name</th><td>{name}</td></tr><tr><th>IsActive</th><td>1</td></tr><tr><th>Id</th><td>8</td></tr>"+
        "<tr><th>CreatedAt</th><td>639000000000000000</td></tr><tr><th>UpdatedAt</th><td></td></tr><tr><th>IsDeleted</th><td>0</td></tr></table></html>";

    internal static async Task Sample(string path,string output)
    {
        using var c=new SQLiteConnection(":memory:");
        c.CreateTable<CultivationExpenseType>();
        LocalArchive.Install(c);
        var row=LocalArchive.ReadLegacy(await File.ReadAllTextAsync(path));
        var line=LocalArchive.Describe(c,row);
        await File.WriteAllTextAsync(output,ArchiveHtml.Render(new(line.Time.Date,false,[line])));
        Console.WriteLine($"{line.Group} / {line.Clock} / {line.Subject} / "+string.Join(" | ",line.Fields.Select(f=>f.Name+" "+f.Value)));
    }

    public static async Task RunAsync()
    {
        var prior=FileSystem.AppDataDirectory;
        FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(prior,"archive-only")).FullName;
        try
        {
            var store=new MobileDb();
            var session=new AppSession(store);
            await session.RegisterOwnerAsync("QA","qa@example.test","test-admin-123");
            await session.LoginAsync("qa@example.test","test-admin-123");
            var db=await store.GetAsync();
            var initialTypes=await db.Table<CultivationExpenseType>().CountAsync();
            var first=Document("أخرى",Guid.NewGuid().ToString("N"),"2021-12-31T20:59:59.999Z");
            var second=Document("&lt;img src=x onerror=bad&gt;",Guid.NewGuid().ToString("N"),"2021-12-31T21:00:00.000Z");
            var later=Document("الماء",Guid.NewGuid().ToString("N"),"2022-01-18T12:00:00.000Z");
            Check((await LocalArchive.ImportLegacyAsync(store,session,[first,second,later,first])).Added==3,"deduplication");
            var report=await LocalArchive.ReadReportAsync(store,session,new(2022,1,1),true);
            Check(report.Lines.Count==2&&report.Initial==2&&report.Imported==2&&report.Added==0,"Yemen month boundary");
            var day=await LocalArchive.ReadReportAsync(store,session,new(2022,1,1),false);
            Check(day.Lines.Count==1&&day.Lines[0].Time.Hour==0,"local midnight");
            var html=ArchiveHtml.Render(report);
            Check(!html.Contains("<img")&&html.Contains("&lt;img")&&html.Contains("نشط")&&
                !html.Contains("639000")&&!html.Contains("CreatedAt")&&!html.Contains("IsActive"),"unsafe or technical HTML");
            Check(report.Filter("IMPORTED","الماء").Lines.Count==1,"search");
            Check(await db.Table<CultivationExpenseType>().CountAsync()==initialTypes&&
                await db.Table<CultivationExpense>().CountAsync()==0,"reading an archive changed the books");
            var before=await LocalArchive.PendingAsync(db);
            var third=Document("أخرى",Guid.NewGuid().ToString("N"),"2022-01-09T03:00:00.000Z");
            try{await LocalArchive.ImportLegacyAsync(store,session,[third,first.Replace("أخرى","مختلف")]);throw new Exception("Conflicting ID accepted");}
            catch(InvalidDataException){}
            Check(await LocalArchive.PendingAsync(db)==before,"partial import");
            foreach(var invalid in new[]{first.Replace("Name","PasswordHash"),first.Replace("أخرى","<script>"),first+"<script>",first.Replace("Id</th>","Name</th>")})
            {
                try{await LocalArchive.ImportLegacyAsync(store,session,[invalid]);throw new Exception("Invalid report accepted");}
                catch(InvalidDataException){}
            }
            var files=new Dictionary<string,byte[]>();
            Task Publish(string file,string mime,string folder,byte[] bytes,CancellationToken token)
            {
                files[folder+file]=bytes;
                return Task.CompletedTask;
            }
            Task Retire(string file,string folder,string hash,CancellationToken token)
            {
                if(files.TryGetValue(folder+file,out var data)&&Convert.ToHexString(SHA256.HashData(data))==hash)
                    files.Remove(folder+file);
                return Task.CompletedTask;
            }
            try
            {
                await LocalArchive.PublishReportsAsync(db,(file,mime,folder,bytes,token)=>
                    folder=="Monthly/"?throw new IOException("interrupted publish"):Publish(file,mime,folder,bytes,token),Retire,default);
                throw new Exception("Write interruption not reported");
            }
            catch(IOException){}
            Check(await LocalArchive.PendingAsync(db)==before,"early acknowledgement");
            await LocalArchive.PublishReportsAsync(db,Publish,Retire,default);
            Check(await LocalArchive.PendingAsync(db)==0,"retry did not complete");
            Check(files.Keys.Count(x=>x.StartsWith("Monthly/Awad-2022-01-"))==1,"monthly output");
            var after=await LocalArchive.ReadReportAsync(store,session,new(2022,1,1),true);
            Check(ArchiveHtml.Render(after)==html,"missing published history");
            await LocalArchive.ImportLegacyAsync(store,session,[third]);
            await LocalArchive.PublishReportsAsync(db,Publish,Retire,default);
            var finalFile=files.Keys.Single(k=>k.StartsWith("Monthly/Awad-2022-01-"));
            Check(Encoding.UTF8.GetString(files[finalFile]).Contains("الماء"),"later publication lost older entries");
            var farm=new Farm{Name="الاسم السابق"};
            await db.InsertAsync(farm);
            farm.Name="اسم جديد";
            await db.UpdateAsync(farm);
            farm.IsDeleted=true;
            await db.UpdateAsync(farm);
            var changes=await LocalArchive.ReadReportAsync(store,session,ArchiveReport.Today,false);
            Check(changes.Lines.Any(x=>x.Action=="DELETE"&&x.Subject=="اسم جديد")&&
                changes.Lines.Any(x=>x.Fields.Any(f=>f.Previous=="الاسم السابق"&&f.Value=="اسم جديد")),"before/after or soft deletion");
            session.Logout();
            try{await LocalArchive.ReadReportAsync(store,session,ArchiveReport.Today,true);throw new Exception("Unauthenticated history");}
            catch(UnauthorizedAccessException){}
            using var legacy=new SQLiteConnection(":memory:");
            legacy.Execute("CREATE TABLE ArchiveEvents (EventId TEXT PRIMARY KEY,TableName TEXT,ActionName TEXT,OccurredUtc TEXT,OldJson TEXT,NewJson TEXT)");
            legacy.Execute("INSERT INTO ArchiveEvents VALUES ('abc','test','action','when',NULL,'data')");
            LocalArchive.Install(legacy);
            Check(legacy.ExecuteScalar<int>("SELECT COUNT(*) FROM ArchiveEvents WHERE Published=0 AND Imported=0 AND NewJson='data'")==1,"old queue lost");
            Console.WriteLine("PASS daily/monthly reports, old HTML import, local midnight, rollback, retry, privacy, change history and migration");
        }
        finally{FileSystem.AppDataDirectory=prior;}
    }
}
