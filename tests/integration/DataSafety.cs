using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

internal static class DataSafety
{
    private static void Assert(bool value,string message)
    {
        if(!value)throw new Exception(message);
    }

    private static async Task Invalid(Func<Task> operation,string message)
    {
        try{await operation();}
        catch(InvalidDataException){return;}
        throw new Exception(message);
    }

    public static async Task RunAsync(MobileDb store,AppSession session,string snapshot)
    {
        var original=(await (await store.GetAsync()).Table<SalesInvoice>().ToListAsync()).Single();
        var cases=new Dictionary<string,string>
        {
            ["null item value"]="UPDATE SalesInvoiceItems SET TotalPrice=NULL",
            ["null paid value"]="UPDATE SalesInvoices SET AmountPaid=NULL",
            ["null boolean"]="UPDATE SalesInvoices SET IsDeleted=NULL",
            ["invalid enum"]="UPDATE SalesInvoices SET PaymentMethod=99",
            ["invalid ticks"]="UPDATE SalesInvoices SET InvoiceDate=0",
            ["fractional quantity"]="UPDATE SalesInvoiceItems SET Quantity=1.5",
            ["cancelled invoice receipt"]="UPDATE SalesInvoices SET Status=2",
            ["unusable admin"]="UPDATE AppUsers SET PasswordHash='!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!'",
            ["future schema"]=$"PRAGMA user_version={Integrity.Version+1}",
            ["unrecognized trigger"]="CREATE TRIGGER UnknownPublisher AFTER INSERT ON Farms BEGIN DELETE FROM Customers; END"
        };
        foreach(var test in cases)
        {
            var path=snapshot+"."+Guid.NewGuid().ToString("N")+".invalid";
            File.Copy(snapshot,path);
            try
            {
                using(var altered=new SQLiteConnection(path))altered.Execute(test.Value);
                await Invalid(async()=>
                {
                    await using var input=File.OpenRead(path);
                    await store.ReplaceDatabaseAsync(input);
                },"Unsafe backup accepted: "+test.Key);
                var remaining=await (await store.GetAsync()).FindAsync<SalesInvoice>(original.Id);
                Assert(remaining.GrossAmount==original.GrossAmount && remaining.AmountPaid==original.AmountPaid,
                    "Invalid import changed financial records: "+test.Key);
                Assert(session.IsAuthenticated,"Rejected import invalidated the current session");
            }
            finally{foreach(var suffix in new[]{"","-wal","-shm"})File.Delete(path+suffix);}
        }

        // The prior summary-sync release is a supported restore source. Its SQL
        // publishers must be removed before any migration writes can invoke them.
        var legacySync=snapshot+".legacy-sync";
        File.Copy(snapshot,legacySync,true);
        using(var old=new SQLiteConnection(legacySync))
        {
            old.Execute("CREATE TABLE LegacyPublisherProbe (Calls INTEGER)");
            old.Execute("CREATE TRIGGER SalesSyncInvoiceINSERT AFTER INSERT ON SalesInvoices BEGIN INSERT INTO LegacyPublisherProbe VALUES(1); END");
            old.Execute("CREATE TRIGGER SalesSyncInvoiceUPDATE AFTER UPDATE ON SalesInvoices BEGIN INSERT INTO LegacyPublisherProbe VALUES(1); END");
        }
        await using(var input=File.OpenRead(legacySync))await store.ReplaceDatabaseAsync(input);
        Assert(!session.IsAuthenticated,"Restore did not revoke the old session");
        Assert((await session.LoginAsync("owner@test.local","password123")).Success,"Restored owner cannot log in");
        var live=await store.GetAsync();
        Assert(await live.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LegacyPublisherProbe")==0,"Imported trigger executed during staging");
        Assert(await live.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'SalesSyncInvoice%'")==0,"Obsolete publishers survived restore");

        // A failing upgrade must roll back column additions and version together.
        var oldFolder=FileSystem.AppDataDirectory;
        try
        {
            FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(oldFolder,"rejected-upgrade")).FullName;
            var upgrading=new MobileDb();
            File.Copy(snapshot,upgrading.DatabasePath,true);
            using(var old=new SQLiteConnection(upgrading.DatabasePath))
            {
                foreach(var t in old.Query<Trigger>("SELECT name AS Name FROM sqlite_master WHERE type='trigger'"))
                    old.Execute("DROP TRIGGER \""+t.Name.Replace("\"","\"\"")+"\"");
                old.Execute("ALTER TABLE SalesInvoices DROP COLUMN InitialCash");
                old.Execute("ALTER TABLE SalesInvoices DROP COLUMN ZakatAfterExpenses");
                old.Execute("UPDATE SalesInvoices SET GrossAmount=123");
                old.Execute("PRAGMA user_version=0");
            }
            await Invalid(async()=>{await upgrading.GetAsync();},"Corrupt historical database upgraded");
            using var after=new SQLiteConnection(upgrading.DatabasePath);
            Assert(after.ExecuteScalar<int>("PRAGMA user_version")==0,"Failed migration advanced version");
            Assert(after.GetTableInfo("SalesInvoices").All(c=>c.Name!="InitialCash" && c.Name!="ZakatAfterExpenses"),"Failed migration left partial schema");
            Assert(after.ExecuteScalar<decimal>("SELECT GrossAmount FROM SalesInvoices LIMIT 1")==123,"Failed migration rewrote source data");
            Assert(upgrading.Snapshots().Any(p=>Path.GetFileName(p).StartsWith("upgrade-")),"Upgrade did not preserve recovery snapshot");
        }
        finally{FileSystem.AppDataDirectory=oldFolder;}
        Console.WriteLine("PASS raw NULL/type/enum validation, rejected import preservation, legacy publisher removal, session revocation and atomic failed upgrade");
    }

    private sealed class Trigger{public string Name{get;set;}="";}
}
