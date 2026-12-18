using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;
using System.Security.Cryptography;
using System.Text.Json;

internal static class RecordTransferChecks
{
    private static void Check(bool value,string label)
    {
        if(!value)throw new Exception("Record transfer: "+label);
    }
    private static async Task Reject<T>(Func<Task> action) where T:Exception
    {
        try {await action();}catch(T){return;}
        throw new Exception("Import should have failed: "+typeof(T).Name);
    }
    public static async Task RunAsync()
    {
        using var key=RSA.Create(3072);
        var doc=JsonSerializer.SerializeToUtf8Bytes(new {
            version=1,farm="اختبار",year=2025,
            sales=new[]{new{page=1,num="I-1",day="2025-02-01",buyer="مشتري",phone="123",
                items=new[]{new{name="صنف",qty=2,price=500}},costs=new[]{new{name="كلفة",amount=50,note="تجربة"}},
                gross=1000,zakat=50,expenses=50,net=900,paid=1000,due=0,paidDate=(string?)null,@ref=(string?)null}},
            expenses=new[]{new{kind="حراثة",amount=200,paid=150,remaining=50,creditor="دائن",note="تجربة",
                @ref="T-1",day="2025-01-01",due="2025-03-01"}}
        });
        byte[] unsigned=[.."AWAD-RECORDS-1\n"u8,..doc];
        byte[] bytes=[..unsigned,..key.SignData(unsigned,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1)];
        var records=RecordTransfer.Decode(bytes,key);
        await Reject<InvalidDataException>(()=>RecordTransfer.ReadAsync(new MemoryStream(bytes)));
        bytes[30]^=1;
        await Reject<InvalidDataException>(()=>Task.FromResult(RecordTransfer.Decode(bytes,key)));
        string original=FileSystem.AppDataDirectory;
        try
        {
            FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(original,"transfer")).FullName;
            var store=new MobileDb();
            var session=new AppSession(store);
            var service=new QatFarmService(store,session);
            await session.RegisterOwnerAsync("مدير","owner@example.test","test-case");
            await Reject<UnauthorizedAccessException>(()=>records.PreviewAsync(store,session));
            Check((await session.LoginAsync("owner@example.test","test-case")).Success,"owner login");
            var first=await records.PreviewAsync(store,session);
            Check(first.Automatic&&first.NewSales==1&&first.NewCosts==1&&first.AddedDebt==50,"empty store preview");
            var db=await store.GetAsync();
            await db.ExecuteAsync("CREATE TRIGGER broken BEFORE INSERT ON CultivationExpenses BEGIN SELECT RAISE(ABORT,'interrupted'); END");
            await Reject<SQLiteException>(()=>records.ApplyAsync(store,session,first));
            await db.ExecuteAsync("DROP TRIGGER broken");
            Check(await db.Table<Farm>().CountAsync()==0&&await db.Table<AuditLog>().CountAsync()==0&&
                await db.Table<Customer>().CountAsync()==0&&await db.Table<SalesInvoice>().CountAsync()==0,"rollback");
            var f=new Farm{Name=records.FarmName};
            await service.SaveFarmAsync(f,FarmOwnership.Shared(new(2025,1,1),30));
            await Reject<InvalidOperationException>(()=>records.ApplyAsync(store,session,first));
            var plan=await records.PreviewAsync(store,session);
            Check(!plan.Automatic&&plan.FarmId==f.Id,"existing agreement requires review");
            await records.ApplyAsync(store,session,plan);
            var snapshot=store.Snapshots().First(p=>Path.GetFileName(p).StartsWith("records-"));
            using(var backup=new SQLiteConnection(snapshot,SQLiteOpenFlags.ReadOnly))
                Check(backup.Table<SalesInvoice>().Count()==0,"snapshot precedes import");
            var invoice=(await service.GetInvoicesAsync(f.Id,2025)).Single();
            Check(invoice.Split!.PartnerRight==210&&invoice.Split.PrivateRight==490,"allocation after costs and recovery");
            var cost=(await service.GetCultivationExpensesAsync(f.Id,2025)).Single();
            Check(cost.Outstanding==50,"partial credit");
            await service.AddCultivationDebtPaymentAsync(cost.Expense.Id,50,PaymentMethod.Cash,"P-1");
            await service.ConfirmZakatPaidAsync(invoice.Invoice.Id,"Z-1");
            Check((await records.PreviewAsync(store,session)).Complete,"preserve subsequent payments");
            await Reject<InvalidOperationException>(()=>records.ApplyAsync(store,session,plan));
            await store.CheckAsync();
            await db.ExecuteAsync("UPDATE CultivationExpenses SET ReceiptNumber='other'");
            await Reject<InvalidOperationException>(()=>records.PreviewAsync(store,session));
            Console.WriteLine("PASS signed record transfer, authorization, rollback, pre-import snapshot, stale previews, split, newer payments and duplicates");
        }
        finally{FileSystem.AppDataDirectory=original;}
    }
}
