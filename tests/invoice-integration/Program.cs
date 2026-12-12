using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

var root=Path.Combine(Path.GetTempPath(),"awad-invoice-test-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var db=new SQLiteAsyncConnection(Path.Combine(root,"fixture.db3"));
try
{
    await db.CreateTablesAsync(CreateFlags.None,typeof(AppUser),typeof(Farm),typeof(Customer),typeof(QatType),
        typeof(DailyExpenseType),typeof(SalesInvoice),typeof(SalesInvoiceItem),typeof(InvoiceExpense),
        typeof(CustomerPayment),typeof(AuditLog));
    var (hash,salt)=PasswordHasher.HashPassword("Fixture-Only-2026");
    await db.InsertAsync(new AppUser {Email="fixture@example.test", FullName="مدير تجريبي", PasswordHash=hash,PasswordSalt=salt,Role=UserRole.Administrator});
    var session=new AppSession(new MobileDb(db));
    if (!(await session.LoginAsync("fixture@example.test","Fixture-Only-2026")).Success) throw new Exception("Fixture login");
    var svc=new QatFarmService(new MobileDb(db),session);
    var farm=new Farm{Name="تجريبي"}; await db.InsertAsync(farm);
    var c=new Customer{Name="المشتري"};await db.InsertAsync(c);
    var other=new Customer{Name="آخر"};await db.InsertAsync(other);
    var type=new QatType{Name="صنف"};await db.InsertAsync(type);
    var expense=new DailyExpenseType{Name="سقي"};await db.InsertAsync(expense);
    var input=new InvoiceEditorModel {FarmId=farm.Id,CustomerId=c.Id,PaymentMethod=PaymentMethod.Credit, ZakatPercent=5,ZakatAfterExpenses=true,
     Items=[new(){QatTypeId=type.Id,Quantity=3,UnitPrice=20000},new(){QatTypeId=type.Id,Quantity=2,UnitPrice=20000}],
     Expenses=[new(){ExpenseTypeId=expense.Id,Amount=20000}]};
    var id=await svc.SaveInvoiceAsync(input);
    var i=await db.GetAsync<SalesInvoice>(id);
    Check(i.GrossAmount==100000 && i.ZakatAmount==4000 && i.NetAmount==76000,"post two differently retained rows with after-cost zakat");
    Check(await db.Table<SalesInvoiceItem>().CountAsync()==2,"persist both rows");
    await Reject(()=>svc.AddCustomerPaymentAsync(other.Id,id,9000,PaymentMethod.Cash,null));
    await Reject(()=>svc.AddCustomerPaymentAsync(c.Id,id,110000,PaymentMethod.Cash,null));
    Check(await db.Table<CustomerPayment>().CountAsync()==0,"rejected receipts have not been inserted");
    await svc.AddCustomerPaymentAsync(c.Id,id,40000,PaymentMethod.Cash,"fixture");
    i=await db.GetAsync<SalesInvoice>(id);
    Check(i.AmountDue==60000&&i.AmountPaid==40000&&i.GrossAmount==100000,"partial collection changes receivables, not sales");
    Check(await db.Table<CustomerPayment>().CountAsync()==1,"one receipt");
    await svc.ConfirmZakatPaidAsync(id,"fixture-zakat");
    Check((await svc.GetPendingZakatAsync()).Count==0,"paid zakat leaves reminders");
    await Reject(()=>svc.ConfirmZakatPaidAsync(id,"replay"));
    Check((await db.GetAsync<SalesInvoice>(id)).ZakatPaymentReference=="fixture-zakat","cannot overwrite zakat payment");

    input.Id=id;input.AmountPaid=0;await Reject(()=>svc.SaveInvoiceAsync(input));
    Check((await db.GetAsync<SalesInvoice>(id)).AmountPaid==40000,"stale edit cannot discard receipts");
    input.AmountPaid=40000; input.InvoiceDate=input.InvoiceDate.AddDays(1);
    await Reject(()=>svc.SaveInvoiceAsync(input));
    input.InvoiceDate=input.InvoiceDate.AddDays(-1); input.AmountPaid=0;
    await db.ExecuteAsync("CREATE TRIGGER simulate_write_failure BEFORE INSERT ON SalesInvoiceItems BEGIN SELECT RAISE(ABORT, 'fixture'); END");
    input.Id=0;
    try {await svc.SaveInvoiceAsync(input);throw new Exception("Expected SQLite error");}
    catch(SQLiteException){}
    Check(await db.Table<SalesInvoice>().CountAsync()==1,"failed line insert rolls back entire invoice");
    Console.WriteLine("Passed SQLite invoice, Arabic zakat basis, receipt isolation/overpayment and rollback.");
}
finally {await db.CloseAsync();Directory.Delete(root,true);}
static void Check(bool x,string m){if(!x)throw new Exception(m);}
static async Task Reject(Func<Task> f){try{await f();}catch(InvalidOperationException){return;}throw new Exception("Expected validation rejection");}
namespace QatFarm.Mobile.Data
{
    // Production service and models with an isolated real SQLite database, no MAUI dependencies.
    public sealed class MobileDb(SQLiteAsyncConnection connection)
    {public Task<SQLiteAsyncConnection> GetAsync()=>Task.FromResult(connection);}
}

