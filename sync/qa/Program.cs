using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".db");
var db=new SQLiteAsyncConnection(path);
await db.CreateTablesAsync<Farm,SalesInvoice>();
await SalesNetwork.InstallAsync(db);
var farm=new Farm { Name="تجريبية" };
await db.InsertAsync(farm);
var invoice=new SalesInvoice{ InvoiceNumber="TEST-1",FarmId=farm.Id,GrossAmount=100,NetAmount=100,AmountPaid=60,AmountDue=40 };
await db.InsertAsync(invoice);
if(await db.ExecuteScalarAsync<int>("select count(*) from SalesSyncOutbox")!=0) throw new Exception("Not opted-in");
var mobile=new MobileDb(db);
try { await SalesNetwork.ConfigureAsync(mobile,"http://localhost",new string('a',40),true);throw new Exception("TLS validation missing"); }
catch(InvalidOperationException) {}
await SalesNetwork.ConfigureAsync(mobile,"https://localhost:"+Environment.GetEnvironmentVariable("AWAD_TLS_PORT"),new string('a',40),true);
if(await SalesNetwork.QueueAsync(mobile,[invoice.Id])!=1) throw new Exception("queue year");
var status=await SalesNetwork.SyncAsync(mobile);
if(status.Pending!=0 || status.Rejected!=0 || status.LastResult!="ok") throw new Exception("publish failed: "+status);
var records=await SalesNetwork.ReadAsync();
if(records.Count!=1 || records[0].Due!=40 || records[0].Revision!=1) throw new Exception("initial state");
invoice.AmountPaid=70;invoice.AmountDue=30;
await db.UpdateAsync(invoice);
if((await SalesNetwork.ReadAsync()).Single().Due!=40) throw new Exception("must remain old before retry");
File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("AWAD_TLS_TEST")!,"drop"),"true");
var lost=await SalesNetwork.SyncAsync(mobile);
if(lost.Pending!=1 || (await SalesNetwork.ReadAsync()).Single().Due!=30) throw new Exception("lost ACK fixture failed");
invoice.AmountPaid=80;invoice.AmountDue=20;
await db.UpdateAsync(invoice);
var replay=await SalesNetwork.SyncAsync(mobile);
if(replay.Pending!=1 || replay.Conflict!=0 || (await SalesNetwork.ReadAsync()).Single().Due!=30) throw new Exception("must replay and keep latest change pending");
var sync=await SalesNetwork.SyncAsync(mobile);
if(sync.Pending!=0 || (await SalesNetwork.ReadAsync()).Single().Due!=20) throw new Exception("latest change absent");
invoice.Status=InvoiceStatus.Cancelled;
await db.UpdateAsync(invoice);
await SalesNetwork.SyncAsync(mobile);
if((await SalesNetwork.ReadAsync()).Single() is not { Status:"Cancelled", Revision:4 }) throw new Exception("cancel absent");
await db.CloseAsync();
File.Delete(path);
Console.WriteLine("SalesNetwork real C# + SQLite + TLS: records, lost ACK, later payment and cancel all passed.");
namespace Microsoft.Maui.Storage {
    public static class SecureStorage {
        public static Storage Default { get; }=new();
        public class Storage {
            private readonly Dictionary<string,string> values=new();
            public Task<string?> GetAsync(string name)=>Task.FromResult(values.GetValueOrDefault(name));
            public Task SetAsync(string name,string val){values[name]=val;return Task.CompletedTask;}
            public bool Remove(string name)=>values.Remove(name);
        }
    }
}
namespace QatFarm.Mobile.Data {
    public class MobileDb(SQLiteAsyncConnection db) { public Task<SQLiteAsyncConnection> GetAsync()=>Task.FromResult(db); }
}
namespace QatFarm.Mobile.Services { public class QatFarmService {} }
