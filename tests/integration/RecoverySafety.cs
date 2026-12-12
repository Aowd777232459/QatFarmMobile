using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

internal static class RecoverySafety
{
    private static readonly string[] Suffixes=["","-wal","-shm","-journal"];
    private static void Check(bool value,string message)
    {
        if(!value)throw new Exception("Startup recovery regression: "+message);
    }
    private static async Task Reject<T>(Func<Task> action,string text="") where T:Exception
    {
        try{await action();}
        catch(T ex)
        {
            Check(text.Length==0 || ex.Message.Contains(text,StringComparison.Ordinal),"wrong rejection: "+ex.Message);
            return;
        }
        throw new Exception("Startup recovery accepted a forbidden operation");
    }
    private static Dictionary<string,byte[]> RawFiles(MobileDb db)=>Suffixes.Where(s=>File.Exists(db.DatabasePath+s))
        .ToDictionary(s=>s,s=>File.ReadAllBytes(db.DatabasePath+s));
    private static void SameRawFiles(MobileDb db,Dictionary<string,byte[]> expected)
    {
        var actual=RawFiles(db);
        Check(actual.Count==expected.Count && expected.All(e=>actual.TryGetValue(e.Key,out var bytes) && bytes.SequenceEqual(e.Value)),
            "original database or sidecars were changed");
    }
    private static void Preserved(MobileDb db,Dictionary<string,byte[]> expected)
    {
        var folder=Path.Combine(Path.GetDirectoryName(db.DatabasePath)!,"snapshots");
        var bundle=Directory.GetDirectories(folder,"damaged-*").Single();
        Check(Directory.GetFiles(bundle).Length==expected.Count,"damaged bundle omitted or invented a raw sidecar");
        foreach(var item in expected)
            Check(File.ReadAllBytes(Path.Combine(bundle,Path.GetFileName(db.DatabasePath)+item.Key)).SequenceEqual(item.Value),
                "damaged bundle was not byte-for-byte: "+item.Key);
        Check(db.Snapshots().All(p=>!p.Contains("damaged-",StringComparison.Ordinal)),"raw damaged files offered as normal restore snapshots");
    }

    public static async Task RunAsync(string backup)
    {
        var oldDirectory=FileSystem.AppDataDirectory;
        var root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"awad-recovery-"+Guid.NewGuid().ToString("N"))).FullName;
        MobileDb Case(string name)
        {
            FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(root,name)).FullName;
            return new MobileDb();
        }
        static async Task Import(MobileDb db,string file)
        {
            await using var source=File.OpenRead(file);
            await db.RecoverDatabaseAsync(source);
        }
        try
        {
            var corrupt=Case("corrupt");
            File.WriteAllBytes(corrupt.DatabasePath,"broken SQLite header — preserved evidence"u8.ToArray());
            await Reject<SQLiteException>(async()=>{await corrupt.GetAsync();});
            // Include every sidecar in the pre-recovery bundle, even if SQLite
            // would otherwise discard the malformed files while attempting to open.
            foreach(var suffix in Suffixes.Where(s=>s.Length>0))
                File.WriteAllBytes(corrupt.DatabasePath+suffix,System.Text.Encoding.UTF8.GetBytes("damaged "+suffix));
            var damaged=RawFiles(corrupt);
            var replaced=0;
            corrupt.Replaced+=()=>replaced++;
            var startupSession=new AppSession(corrupt);
            await Reject<SQLiteException>(()=>corrupt.RecoverDatabaseAsync(new MemoryStream([1,2,3])));
            SameRawFiles(corrupt,damaged);
            Check(replaced==0 && !startupSession.IsAuthenticated,"invalid import emitted replacement or authenticated a user");
            await Import(corrupt,backup);
            await corrupt.CheckAsync();
            Check(replaced==1 && !startupSession.IsAuthenticated,"successful recovery must revoke sessions without automatic login");
            Preserved(corrupt,damaged);
            Check((await startupSession.LoginAsync("owner@test.local","password123")).Success,"backup owner cannot log into recovered data");
            var recoveredInvoice=(await (await corrupt.GetAsync()).Table<SalesInvoice>().ToListAsync()).Single();
            Check(recoveredInvoice.GrossAmount==500 && recoveredInvoice.AmountPaid==250,"recovered financial records changed");
            Console.WriteLine("PASS corrupt startup recovery, rejected import preservation, exact damaged DB/sidecar retention and one replacement event");

            await Reject<InvalidOperationException>(()=>Import(corrupt,backup),"قاعدة البيانات سليمة");
            Check(replaced==1 && startupSession.IsAuthenticated,"healthy recovery attempt revoked the current session");
            var pristine=Case("healthy-uninitialized");
            File.Copy(backup,pristine.DatabasePath);
            var pristineEvents=0;
            pristine.Replaced+=()=>pristineEvents++;
            await Reject<InvalidOperationException>(()=>Import(pristine,backup),"نجح فتح قاعدة البيانات الحالية");
            await pristine.CheckAsync();
            Check(pristineEvents==0 && (await (await pristine.GetAsync()).Table<SalesInvoice>().ToListAsync()).Single().GrossAmount==500,
                "unauthenticated startup route replaced a healthy unopened database");
            Console.WriteLine("PASS healthy initialized and unopened databases deny unauthenticated startup replacement");

            var newer=Case("newer-schema");
            File.Copy(backup,newer.DatabasePath);
            using(var connection=new SQLiteConnection(newer.DatabasePath))connection.Execute($"PRAGMA user_version={Integrity.Version+1}");
            await Reject<InvalidDataException>(async()=>{await newer.GetAsync();},"إصدار أحدث");
            var newerBytes=RawFiles(newer);
            var newerEvents=0;
            newer.Replaced+=()=>newerEvents++;
            await Reject<InvalidDataException>(()=>Import(newer,backup),"مخطط أقدم");
            SameRawFiles(newer,newerBytes);
            Check(newerEvents==0,"future-schema rejection emitted a replacement event");
            using(var connection=new SQLiteConnection(newer.DatabasePath,SQLiteOpenFlags.ReadOnly))
                Check(connection.ExecuteScalar<int>("PRAGMA user_version")==Integrity.Version+1,"future schema was downgraded");
            Console.WriteLine("PASS newer schema remains byte-identical and cannot be downgraded through recovery");

            var failedUpgrade=Case("failed-upgrade");
            File.Copy(backup,failedUpgrade.DatabasePath);
            using(var connection=new SQLiteConnection(failedUpgrade.DatabasePath))
            {
                foreach(var trigger in connection.Query<Trigger>("SELECT name AS Name FROM sqlite_master WHERE type='trigger'"))
                    connection.Execute("DROP TRIGGER \""+trigger.Name.Replace("\"","\"\"")+"\"");
                connection.Execute("ALTER TABLE SalesInvoices DROP COLUMN InitialCash");
                connection.Execute("ALTER TABLE SalesInvoices DROP COLUMN ZakatAfterExpenses");
                connection.Execute("UPDATE SalesInvoices SET GrossAmount=123");
                connection.Execute("PRAGMA user_version=0");
            }
            await Reject<InvalidDataException>(async()=>{await failedUpgrade.GetAsync();});
            var failedBytes=RawFiles(failedUpgrade);
            await Import(failedUpgrade,backup);
            await failedUpgrade.CheckAsync();
            Preserved(failedUpgrade,failedBytes);
            Check((await (await failedUpgrade.GetAsync()).Table<SalesInvoice>().ToListAsync()).Single().GrossAmount==500,
                "validated backup did not recover a database whose migration failed");
            Console.WriteLine("PASS failed-upgrade database recovers without rewriting or losing the failed original");
        }
        finally{FileSystem.AppDataDirectory=oldDirectory;}
    }
    private sealed class Trigger{public string Name{get;set;}="";}
}
