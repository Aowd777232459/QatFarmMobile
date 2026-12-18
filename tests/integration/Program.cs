using Microsoft.Maui.Storage;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Services;
using SQLite;

static void Assert(bool ok,string issue){if(!ok)throw new Exception(issue);}
static async Task Reject<T>(Func<Task> run) where T:Exception{
    try{await run();}catch(T e){Console.WriteLine($"Rejected: {e.Message}");return;}
    throw new Exception("Invalid transaction was accepted");
}

if (args is ["archive", var htmlFile, var targetFile]){await ArchiveChecks.Sample(htmlFile,targetFile);return;}
if (args is ["upgrade",var directory])
{
    FileSystem.AppDataDirectory=directory;
    var upgraded=new MobileDb();
    await upgraded.CheckAsync();
    var cn=await upgraded.GetAsync();
    var first=(await cn.Table<SalesInvoice>().ToListAsync()).Single();
    Assert(first.AmountDue==250.5m && first.AmountPaid==250 && !first.ZakatAfterExpenses,"incorrect migration");
    Assert(await cn.ExecuteScalarAsync<int>("PRAGMA user_version")==Integrity.Version,"version");
    return;
}
Directory.CreateDirectory(FileSystem.AppDataDirectory);
var store=new MobileDb();
var login=new AppSession(store);
var service=new QatFarmService(store,login);
var db=await store.GetAsync();
await login.RegisterOwnerAsync("مالك","owner@test.local","password123");
Assert((await login.LoginAsync("owner@test.local","password123")).Success,"login");
var farm=new Farm{Name="وادي"};
var customer=new Customer{Name="سالم"};
await service.SaveFarmAsync(farm,new(){StartDate=DateTime.Today.AddYears(-1),OpeningLoss=100,OwnerPercent=50,ShareOfPartnerPercent=50});
await service.SaveCustomerAsync(customer);
var day=DateTime.Today;

await service.SaveCultivationExpenseAsync(new(){ExpenseDate=day.AddDays(-1),FarmId=farm.Id,ExpenseTypeId=1,Amount=50});
var sale=new InvoiceEditorModel{FarmId=farm.Id,CustomerId=customer.Id,AmountPaid=200,PaymentMethod=PaymentMethod.Mixed,CashPortion=60,
    Items=[new(){QatTypeId=1,Quantity=2,UnitPrice=200},new(){QatTypeId=2,Quantity=1,UnitPrice=100}],
    Expenses=[new(){ExpenseTypeId=1,Amount=20}],ZakatAfterExpenses=true,ZakatPercent=5};
var before=await LocalArchive.PendingAsync(db);
await db.ExecuteAsync("CREATE TRIGGER fail BEFORE INSERT ON SalesInvoiceItems WHEN NEW.QatTypeId=2 BEGIN SELECT RAISE(ABORT,'Test interrupted write');END");
await Reject<SQLiteException>(()=>service.SaveInvoiceAsync(sale));
Assert(await db.Table<SalesInvoice>().CountAsync()==0 && before==await LocalArchive.PendingAsync(db),"partial invoice or archive event");
await db.ExecuteAsync("DROP TRIGGER fail");
var id=await service.SaveInvoiceAsync(sale);
await Reject<InvalidOperationException>(()=>service.AddCustomerPaymentAsync(customer.Id,id,301,PaymentMethod.Cash,null));
Assert(await db.Table<CustomerPayment>().CountAsync()==0,"stray receipt");
await service.AddCustomerPaymentAsync(customer.Id,id,50,PaymentMethod.Transfer,"p1");
await Reject<InvalidOperationException>(()=>service.CancelInvoiceAsync(id));
var details=await service.GetInvoiceDetailsAsync(id);
Assert(details.Invoice.ZakatAmount==24 && details.Invoice.AmountDue==250 && details.Items.Count==2,"invoice");
await service.ConfirmZakatPaidAsync(id,"z1");
await Reject<InvalidOperationException>(()=>service.ConfirmZakatPaidAsync(id,"z2"));
await db.InsertAsync(new FarmPartnerMovement{FarmId=farm.Id,Amount=10,Day=day,Kind="advance",FundingAccount="cash",Reference="A"});
await store.CheckAsync();
var gl=GeneralJournal.Read(db.GetConnection(),day.AddYears(-1),day);
decimal Net(string code)=>gl.Balances.Where(b=>b.Code==code).Sum(b=>b.EndDr-b.EndCr)/100m;
Assert(Net("101")==60-50-20-24-10 && Net("102")==190 && Net("110")==250 && Net("202")==0 && Net("203")==-66.5m,"account reconciliation");
var summary=await service.GetAnnualFinanceSummaryAsync(farm.Id,day.Year);
Assert(summary.SafeDistributableProfit<=306,"yearly loss recovery");
Assert(summary.CollectedDuringYear==250 && summary.CollectedSales==250 && summary.CollectionIssues.Count==0,"dated collections");
var original = details.Invoice;
original.InvoiceDate=day.AddYears(-1);
var priorSale = AnalyticalCollections.Build([original],await service.InvoiceReceiptsAsync(id),farm.Id,day.AddYears(-1),day.AddDays(-1));
var newReceipt = AnalyticalCollections.Build([original],await service.InvoiceReceiptsAsync(id),farm.Id,day,day);
Assert(priorSale.Total==200 && newReceipt.Total==50,"previous period receipt double count");
Console.WriteLine("PASS earlier invoice, later collection and year cutoff");
Console.WriteLine("PASS atomic invoices, archive, mixed receipts, collection, zakat, settlement and ledger");
await store.SaveBeforeUpdateAsync(login);
using(var check=new SQLiteConnection(store.Snapshots().Single(x=>Path.GetFileName(x).StartsWith("upgrade-")), SQLiteOpenFlags.ReadOnly))
    Assert(check.Table<SalesInvoice>().Count()==1 && check.Table<SalesInvoiceItem>().Count()==2,"preinstall snapshot");
await Reject<UnauthorizedAccessException>(()=>store.SaveBeforeUpdateAsync(new AppSession(store)));
var snapshot=await store.CreateBackupSnapshotAsync();
await Reject<SQLiteException>(()=>store.ReplaceDatabaseAsync(new MemoryStream([1,2,3])));
var bad=snapshot+".bad";
File.Copy(snapshot,bad);
using(var broken=new SQLiteConnection(bad))broken.Execute("UPDATE SalesInvoiceItems SET TotalPrice=0");
await Reject<InvalidDataException>(async()=>{using var file=File.OpenRead(bad);await store.ReplaceDatabaseAsync(file);});
Assert((await service.GetInvoiceDetailsAsync(id)).Invoice.GrossAmount==500,"loss after invalid import");
await service.SaveFarmAsync(new Farm{Name="مزرعة جديدة"},FarmOwnership.Private(day));
using(var file=File.OpenRead(snapshot))await store.ReplaceDatabaseAsync(file);
Assert(!login.IsAuthenticated,"restore retained the previous login session");
Assert((await login.LoginAsync("owner@test.local","password123")).Success,"restored login");
Assert((await service.GetFarmsAsync()).Count==1 && store.Snapshots().Any(s=>s.Contains("restore-")),"restore/rollback");
await store.CheckAsync();
Console.WriteLine("PASS snapshot, corruption rejection, recovery and re-open");
await SyncArchiveSafety.RunAsync(store,login);
await DataSafety.RunAsync(store,login,snapshot);

var oldDir=FileSystem.AppDataDirectory;
FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(oldDir,"peer")).FullName;
var peer=new MobileDb();
var peerSession=new AppSession(peer);
await peerSession.RegisterOwnerAsync("ثان","peer@test.local","password123");
await peerSession.LoginAsync("peer@test.local","password123");
var peerService=new QatFarmService(peer,peerSession);
async Task Sync(bool badCode=false,bool reverse=false)
{
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var code=PhoneSync.NewCode();
    var send=PhoneSync.SendAsync(reverse?peer:store,reverse?peerSession:login,System.Net.IPAddress.Loopback,code,timeout.Token);
    var receive=PhoneSync.ReceiveAsync(reverse?store:peer,reverse?login:peerSession,System.Net.IPAddress.Loopback,badCode?PhoneSync.NewCode():code,timeout.Token);
    try{await Task.WhenAll(send,receive);}
    catch
    {
        // The receiver can close its socket after rejecting a conflict; inspect
        // that rejection rather than accepting an unrelated transport failure.
        var failure=(badCode?send.Exception:receive.Exception)?.GetBaseException();
        if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        throw;
    }
}
await Reject<System.Security.Cryptography.CryptographicException>(()=>Sync(true));
Assert((await peerService.GetFarmsAsync()).Count==0,"wrong code wrote data");
await Sync();
await Sync();
Assert((await peerService.GetInvoicesAsync(farm.Id,day.Year)).Count==1 && (await peerService.GetUsersAsync()).Single().Email=="peer@test.local","repeat sync, credentials");
await peerService.SaveCustomerAsync(new(){Name="من الجهاز الآخر"});
await Sync(reverse:true);
Assert((await service.GetCustomersAsync()).Count==2,"reverse sync");
await peerService.SaveFarmAsync(new(){Name="قيد منفصل"},FarmOwnership.Private(day));
await service.SaveFarmAsync(new(){Name="مستقل"},FarmOwnership.Private(day));
await Reject<InvalidDataException>(()=>Sync());
Assert((await peerService.GetFarmsAsync()).Any(f=>f.Name=="قيد منفصل"),"conflict lost local edit");
Console.WriteLine("PASS encrypted TCP exchange, wrong code, duplicate sync, reverse and conflict");

var legacyDir=Directory.CreateDirectory(Path.Combine(oldDir,"old")).FullName;
FileSystem.AppDataDirectory=legacyDir;
var upgrade=new MobileDb();
File.Copy(snapshot,upgrade.DatabasePath);
using(var legacy=new SQLiteConnection(upgrade.DatabasePath))
{
    foreach(var t in legacy.Query<TriggerName>("SELECT name AS Name FROM sqlite_master WHERE type='trigger'"))
        legacy.Execute("DROP TRIGGER ["+t.Name+"]");
    foreach(var table in new[]{"FarmSettlementPolicies","FarmPartnerMovements","LedgerVouchers","ArchiveSeeded","ArchiveEvents"})
        legacy.Execute("DROP TABLE "+table);
    legacy.Execute("ALTER TABLE SalesInvoices DROP COLUMN InitialCash");
    legacy.Execute("ALTER TABLE SalesInvoices DROP COLUMN ZakatAfterExpenses");
    legacy.Execute("UPDATE SalesInvoices SET ZakatAmount=25,NetAmount=455");
    legacy.Execute("PRAGMA user_version=0");
}
var migrated=await upgrade.GetAsync();
await upgrade.CheckAsync();
var historic=await migrated.FindAsync<SalesInvoice>(id);
Assert(historic.ZakatAmount==25 && !historic.ZakatAfterExpenses && historic.InitialCash==null &&
       historic.AmountPaid==250 && historic.AmountDue==250 && historic.InvoiceNumber==details.Invoice.InvoiceNumber,"changed old invoice");
Assert(await migrated.Table<SalesInvoiceItem>().CountAsync()==2 && await migrated.Table<CustomerPayment>().CountAsync()==1,"legacy links");
Assert((await new AppSession(upgrade).LoginAsync("owner@test.local","password123")).Success,"legacy login");
var prior=upgrade.Snapshots().Single(x=>x.Contains("upgrade-"));
using(var stream=File.OpenRead(prior))await upgrade.ReplaceDatabaseAsync(stream);
await upgrade.CheckAsync();
Assert(await (await upgrade.GetAsync()).Table<SalesInvoice>().CountAsync()==1,"restoring pre-upgrade backup");
Console.WriteLine("PASS 1.2.1 schema to current version, user access, links and historical backup");
var document="فاتورة متعددة الأصناف "+new string('م',800);
var wrapped=PdfLines.Wrap(document,line=>line.Length,40).ToArray();
Assert(wrapped.All(l=>l.Length<=40) && string.Concat(wrapped).Replace(" ","")==document.Replace(" ",""),"PDF wrapping lost text");
Console.WriteLine("PASS Arabic line wrapping");
await ArchiveChecks.RunAsync();
await FarmOwnershipChecks.RunAsync();
await RecordTransferChecks.RunAsync();
await DashboardChecks.RunAsync();
await UpdateChecks.RunAsync();
await AccountingSafety.RunAsync();
await RecoverySafety.RunAsync(snapshot);
class TriggerName{public string Name{get;set;}="";}
