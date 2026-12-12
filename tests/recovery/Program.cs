using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;
using System.Text;

var dir=Directory.CreateTempSubdirectory("awad-recovery-test-");
var root=dir.FullName;
try
{
    FileSystem.AppDataDirectory=root;
    FileSystem.CacheDirectory=Directory.CreateDirectory(Path.Combine(root,"cache")).FullName;
    var old=Path.Combine(root,"legacy-source.db3");
    var live=Path.Combine(root,"working.db3");
    var migration=new DatabaseRecovery(live);
    await Seed(old,"LEGACY",21_000,4_000);
    await Seed(live,"CURRENT",10_000,100);
    await using (var invalid=new MemoryStream(Encoding.UTF8.GetBytes("{\"json\":\"this is not a database\"}")))
        await Fails<InvalidDataException>(()=>migration.StageAsync(invalid,DatabaseRecovery.ValidateAsync));
    Is(!migration.HasPending,"text import cannot stage");
    Equal(await Number(live,"GrossAmount"),10_000,"working sale unchanged after invalid import");
    var other=Path.Combine(root,"other.db3");
    var unrelated=new SQLiteAsyncConnection(other);
    await unrelated.ExecuteAsync("CREATE TABLE Farms(Id INTEGER PRIMARY KEY, Name TEXT)");
    await unrelated.CloseAsync();
    await using(var wrong=File.OpenRead(other))
        await Fails<InvalidDataException>(()=>migration.StageAsync(wrong,DatabaseRecovery.ValidateAsync));
    Is(!migration.HasPending,"unrelated SQLite database cannot stage");

    await using(var source=File.OpenRead(old))
    {
        await Fails<InvalidOperationException>(()=>migration.StageAsync(source,
            _=>Task.FromException(new InvalidOperationException("fixture migration aborted"))));
    }
    Is(!migration.HasPending,"failed migration cannot stage");
    await using(var source=File.OpenRead(old))
        await migration.StageAsync(source,async path=>{
            await DatabaseRecovery.ValidateAsync(path);
            var prepared=new SQLiteAsyncConnection(path);
            await prepared.CreateTableAsync<FarmSettlementPolicy>();
            await LocalArchive.InstallAsync(prepared);
            await prepared.CloseAsync();
        });
    Is(new DatabaseRecovery(live).HasPending,"stage persists through a simulated restart");
    Equal(await Number(live,"GrossAmount"),10_000,"live file unchanged while stage is pending");
    // Simulate a validator that detects a failure only after the candidate was placed live.
    await Fails<InvalidOperationException>(()=>new DatabaseRecovery(live).ApplyAsync(path=>
        path==live ? Task.FromException(new InvalidOperationException("acceptance failed")) : DatabaseRecovery.ValidateAsync(path)));
    Equal(await Number(live,"GrossAmount"),10_000,"post-swap failure rolls back original invoice");
    Equal(await Number(live,"AmountPaid"),100,"post-swap failure rolls back original receipt");
    Is(!migration.HasPending,"failed install cannot re-run at next startup");

    await using(var source=File.OpenRead(old))
        await migration.StageAsync(source,DatabaseRecovery.ValidateAsync);
    await new DatabaseRecovery(live).ApplyAsync();
    Equal(await Number(live,"GrossAmount"),21_000,"original invoice imported");
    Equal(await Number(live,"AmountPaid"),4_000,"posted receipt imported");
    Equal(await Number(old,"GrossAmount"),21_000,"source copy stays untouched");
    Equal(await Number(migration.PreviousPath,"GrossAmount"),10_000,"pre-restore ledger retained");
    Is(!migration.HasPending,"staged import is applied exactly once");
    await new DatabaseRecovery(live).ApplyAsync();

    var db=new SQLiteAsyncConnection(live);
    await LocalArchive.InstallAsync(db);
    var first=await LocalArchive.PendingAsync(db);
    await Fails<InvalidOperationException>(()=>db.RunInTransactionAsync(tx=>{
        tx.Execute("UPDATE SalesInvoices SET Status=2");
        throw new InvalidOperationException("cancel rolled back");
    }));
    Is(await LocalArchive.PendingAsync(db)==first,"rolled-back cancellation does not archive");
    await db.ExecuteAsync("UPDATE SalesInvoices SET Status=2");
    await db.ExecuteAsync("UPDATE SalesInvoices SET Notes='تعديل مستقل'");
    await db.CloseAsync();
    db=new SQLiteAsyncConnection(live);
    await LocalArchive.InstallAsync(db);
    Is(await LocalArchive.PendingAsync(db)==first+2,"committed changes remain queued across restart, initial snapshots not duplicated");
    await db.CloseAsync();

    var pdf=Path.Combine(FileSystem.CacheDirectory,"Invoice-TEST.pdf");
    await File.WriteAllTextAsync(pdf,"%PDF-1.4\nfixture\n%%EOF\n");
    await LocalArchive.StagePdfAsync(pdf);
    var spool=Path.Combine(root,"ArchivePdfOutbox");
    Is(!Directory.Exists(spool),"opt-out does not stage PDF");
    LocalArchive.Enabled=true;
    await LocalArchive.StagePdfAsync(pdf);
    await LocalArchive.StagePdfAsync(pdf);
    File.Delete(pdf);
    Is(Directory.GetFiles(spool,"*.pdf").Length==1,"spooled PDF survives cache eviction and duplicate staging");
    await File.WriteAllTextAsync(pdf,"%PDF-1.4\ntruncated");
    await Fails<InvalidDataException>(()=>LocalArchive.StagePdfAsync(pdf));
    Console.WriteLine("PASS: real SQLite staged migration, rollback, archive outbox and PDF durability");
}
finally{dir.Delete(recursive:true);}

static async Task Seed(string path,string number,decimal gross,decimal paid)
{
    var db=new SQLiteAsyncConnection(path);
    await db.EnableWriteAheadLoggingAsync();
    await db.CreateTablesAsync(CreateFlags.None,typeof(AppUser),typeof(Farm),typeof(Customer),typeof(Creditor),
        typeof(QatType),typeof(SalesInvoice),typeof(SalesInvoiceItem),typeof(InvoiceExpense),
        typeof(CultivationExpense),typeof(CustomerPayment),typeof(CultivationDebtPayment));
    await db.InsertAsync(new AppUser{Email="example@test.invalid",FullName="مدير للتجربة",PasswordHash="testhash",PasswordSalt="testsalt",Role=UserRole.Administrator});
    await db.InsertAsync(new Farm{Name="مزرعة للتجربة"});
    await db.InsertAsync(new Customer{Name="عميل للتجربة"});
    await db.InsertAsync(new SalesInvoice{InvoiceNumber=number,FarmId=1,CustomerId=1,GrossAmount=gross,
        AmountPaid=paid,AmountDue=gross-paid,ZakatAmount=300,Status=InvoiceStatus.Posted});
    await db.InsertAsync(new SalesInvoiceItem{InvoiceId=1,QatTypeId=1,Quantity=3,UnitPrice=gross/3,TotalPrice=gross});
    await db.InsertAsync(new CustomerPayment{CustomerId=1,SalesInvoiceId=1,Amount=paid,PaymentMethod=PaymentMethod.Cash});
    await db.CloseAsync();
    await DatabaseRecovery.ValidateAsync(path);
}
static async Task<decimal> Number(string path,string column)
{
    var db=new SQLiteAsyncConnection(path,SQLiteOpenFlags.ReadOnly);
    try{return await db.ExecuteScalarAsync<decimal>($"SELECT {column} FROM SalesInvoices LIMIT 1");}
    finally{await db.CloseAsync();}
}
static async Task Fails<T>(Func<Task> f) where T:Exception
{
    try{await f();}
    catch(T){return;}
    throw new Exception($"Expected {typeof(T).Name}");
}
static void Is(bool x,string message){if(!x)throw new Exception(message);}
static void Equal(decimal actual,decimal expected,string message)=>Is(actual==expected,message+$": {actual} != {expected}");
