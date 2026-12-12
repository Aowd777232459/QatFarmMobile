using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using SQLite;

namespace QatFarm.Mobile.Services;

public sealed class NetworkSale
{
    public string Number {get;set;}="";
    public string Origin {get;set;}="";
    public string Farm {get;set;}="";
    public string Date {get;set;}="";
    public string Status {get;set;}="";
    public decimal Gross {get;set;}
    public decimal Expenses {get;set;}
    public decimal Zakat {get;set;}
    public decimal Net {get;set;}
    public decimal Paid {get;set;}
    public decimal Due {get;set;}
    public long Revision {get;set;}
    public long ExpectedRevision {get;set;}
}

public static class SalesNetwork
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect=false }) { Timeout=TimeSpan.FromSeconds(10) };
    private static readonly SemaphoreSlim Gate = new(1,1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web){NumberHandling=JsonNumberHandling.AllowReadingFromString};
    private const string ConfigKey="qatfarm_sales_network_v1", OriginKey="qatfarm_sales_origin_v1", DeviceKey="awad_sales_credential_v2";
    private sealed record Config(string Url,string Token,bool Publish);
    private sealed record Ack(long Revision);
    public sealed record QueueStatus(int Pending,int Conflict,int Rejected,string LastResult);
    public sealed class StoredChange
    {
        public string Number { get; set; }="";
        public long InvoiceId { get; set; }
        public string Marker { get; set; }="";
    }

    public sealed class Packet
    {
        public string Marker { get; set; }="";
        public string Body { get; set; }="";
    }

    private static Uri Endpoint(string url)
    {
        if(!Uri.TryCreate(url.Trim(),UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps ||
           !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
           uri.AbsolutePath!="/")
            throw new InvalidOperationException("أدخل عنوان خادم HTTPS فقط، دون مسار إضافي.");
        return new Uri(uri,"/v2/sales");
    }

    private static string Destination(Config c) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Endpoint(c.Url).AbsoluteUri)));

    private static async Task<Config?> GetConfig()
    {
        var raw=await SecureStorage.Default.GetAsync(ConfigKey);
        return raw is null?null:JsonSerializer.Deserialize<Config>(raw,Json);
    }

    public static async Task<(bool Configured,string Url,bool Publish)> SettingsAsync()
    {
        var c=await GetConfig();
        return (c is not null,c?.Url??"",c?.Publish??false);
    }

    public static async Task ConfigureAsync(MobileDb database,string url,string token,bool publish)
    {
        var endpoint=Endpoint(url);
        if(token.Trim().Length<32 || token.Any(char.IsWhiteSpace))throw new InvalidOperationException("أدخل مفتاح وصول صحيحًا.");
        var c=new Config(endpoint.GetLeftPart(UriPartial.Authority),token.Trim(),publish);
        var db=await database.GetAsync();
        await Gate.WaitAsync();
        try
        {
            // Fail closed if the secure setting write fails. Changes do not
            // publish until both the credential and its destination match.
            await db.ExecuteAsync("DELETE FROM SalesSyncDestination");
            await SecureStorage.Default.SetAsync(ConfigKey,JsonSerializer.Serialize(c,Json));
            if (publish) await ActivateAsync(db,c);
        }
        finally{Gate.Release();}
    }

    public static async Task DisconnectAsync(MobileDb database)
    {
        var db=await database.GetAsync();
        await Gate.WaitAsync();
        try
        {
            await db.ExecuteAsync("DELETE FROM SalesSyncDestination");
            SecureStorage.Default.Remove(ConfigKey);
        }
        finally{Gate.Release();}
    }

    private static async Task<string> Secret(string name,int bytes)
    {
        var value=await SecureStorage.Default.GetAsync(name);
        if(!string.IsNullOrEmpty(value))return value;
        value=Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
        await SecureStorage.Default.SetAsync(name,value);
        return value;
    }

    private static HttpRequestMessage Request(HttpMethod method,Config c)
    {
        var request=new HttpRequestMessage(method,Endpoint(c.Url));
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",c.Token);
        return request;
    }

    public static async Task<List<NetworkSale>> ReadAsync()
    {
        var c=await GetConfig()??throw new InvalidOperationException("اضبط الاتصال بالخادم أولًا.");
        using var request=Request(HttpMethod.Get,c);
        using var response=await Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<NetworkSale>>(Json)??[];
    }

    public static async Task InstallAsync(SQLiteAsyncConnection db)
    {
        await db.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS SalesSyncDestination (
              Id INTEGER PRIMARY KEY CHECK(Id=1), Destination TEXT NOT NULL
            )
            """);
        await db.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS SalesSyncOutbox (
              Destination TEXT NOT NULL, Number TEXT NOT NULL, InvoiceId INTEGER NOT NULL,
              Marker TEXT NOT NULL, State TEXT NOT NULL DEFAULT 'pending',
              PRIMARY KEY(Destination,Number)
            )
            """);
        await db.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS SalesSyncRevision (
              Destination TEXT NOT NULL, Number TEXT NOT NULL, Revision INTEGER NOT NULL CHECK(Revision>0),
              PRIMARY KEY(Destination,Number)
            )
            """);
        await db.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS SalesSyncFlight (
              Destination TEXT NOT NULL, Number TEXT NOT NULL, Marker TEXT NOT NULL, Body TEXT NOT NULL,
              PRIMARY KEY(Destination,Number)
            )
            """);
        foreach(var when in new[]{"INSERT","UPDATE"})
            await db.ExecuteAsync($"""
                CREATE TRIGGER IF NOT EXISTS SalesSyncInvoice{when}
                AFTER {when} ON SalesInvoices
                WHEN NEW.Status IN (1,2)
                BEGIN
                    INSERT INTO SalesSyncOutbox(Destination,Number,InvoiceId,Marker,State)
                    SELECT Destination,NEW.InvoiceNumber,NEW.Id,lower(hex(randomblob(16))),'pending'
                    FROM SalesSyncDestination WHERE Id=1
                    ON CONFLICT(Destination,Number) DO UPDATE
                    SET InvoiceId=excluded.InvoiceId,Marker=excluded.Marker,State='pending';
                END
                """);
    }

    private static Task<int> ActivateAsync(SQLiteAsyncConnection db,Config c) =>
        db.ExecuteAsync("INSERT INTO SalesSyncDestination(Id,Destination) VALUES(1,?) ON CONFLICT(Id) DO UPDATE SET Destination=excluded.Destination WHERE Destination<>excluded.Destination",Destination(c));

    public static async Task<int> QueueAsync(MobileDb database,IEnumerable<long> invoiceIds)
    {
        var db=await database.GetAsync();
        await Gate.WaitAsync();
        try
        {
            if(await GetConfig() is not {Publish:true} c) return 0;
            await ActivateAsync(db,c);
            var total=0;
            await db.RunInTransactionAsync(tx=>{
                foreach(var id in invoiceIds.Distinct())
                    total+=tx.Execute("""
                        INSERT INTO SalesSyncOutbox(Destination,Number,InvoiceId,Marker,State)
                        SELECT ?,InvoiceNumber,Id,lower(hex(randomblob(16))),'pending'
                        FROM SalesInvoices WHERE Id=? AND Status IN (1,2)
                        ON CONFLICT(Destination,Number) DO UPDATE SET InvoiceId=excluded.InvoiceId,Marker=excluded.Marker,State='pending'
                        """,Destination(c),id);
            });
            return total;
        }
        finally{Gate.Release();}
    }

    // The database trigger already enqueues this committed change, even
    // offline. This hook must not cause a local sale/cancel to fail on telco
    // errors; the app-open worker performs the network transfer separately.
    public static async Task<string> PublishAsync(QatFarmService _,long __)
    {
        try{return await GetConfig() is {Publish:true}?"queued":"local";}
        catch{return "failed";}
    }

    private static async Task<QueueStatus> StatsAsync(SQLiteAsyncConnection db,string target,string result)
    {
        async Task<int> Count(string state) => await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM SalesSyncOutbox WHERE Destination=? AND State=?",target,state);
        return new(await Count("pending"),await Count("conflict"),await Count("rejected"),result);
    }

    public static async Task<QueueStatus> SyncAsync(MobileDb database)
    {
        var db=await database.GetAsync();
        return await SyncAsync(db,8,CancellationToken.None);
    }

    private static async Task SetStateAsync(SQLiteAsyncConnection db,string target,StoredChange change,string state,Packet? packet=null)
    {
        await db.RunInTransactionAsync(tx=>{
            if(packet is not null)
                tx.Execute("DELETE FROM SalesSyncFlight WHERE Destination=? AND Number=? AND Marker=?",target,change.Number,packet.Marker);
            if(state=="conflict")
                tx.Execute("UPDATE SalesSyncOutbox SET State=? WHERE Destination=? AND Number=?",state,target,change.Number);
            else
                tx.Execute("UPDATE SalesSyncOutbox SET State=? WHERE Destination=? AND Number=? AND Marker=?",state,target,change.Number,packet?.Marker??change.Marker);
        });
    }

    private static async Task<QueueStatus> SyncAsync(SQLiteAsyncConnection db,int batch,CancellationToken stop)
    {
        await Gate.WaitAsync(stop);
        try
        {
            if(await GetConfig() is not {Publish:true} c) return new(0,0,0,"reader");
            await ActivateAsync(db,c);
            var target=Destination(c);
            var origin=await Secret(OriginKey,16);
            var device=await Secret(DeviceKey,32);
            var changes=await db.QueryAsync<StoredChange>(
                "SELECT Number,InvoiceId,Marker FROM SalesSyncOutbox WHERE Destination=? AND State='pending' ORDER BY rowid LIMIT ?",target,batch);
            var result="ok";
            foreach(var change in changes)
            {
                stop.ThrowIfCancellationRequested();
                Packet? packet=null;
                await db.RunInTransactionAsync(tx=>{
                    packet=tx.Query<Packet>("SELECT Marker,Body FROM SalesSyncFlight WHERE Destination=? AND Number=?",target,change.Number).SingleOrDefault();
                    if(packet is not null) return;
                    var i=tx.Find<SalesInvoice>(change.InvoiceId);
                    if(i is null || i.InvoiceNumber!=change.Number || i.Status==InvoiceStatus.Draft) return;
                    var farm=tx.Find<Farm>(i.FarmId);
                    if(farm is null) return;
                    var revision=tx.ExecuteScalar<long>("SELECT COALESCE(MAX(Revision),0) FROM SalesSyncRevision WHERE Destination=? AND Number=?",target,change.Number);
                    var row=new NetworkSale{Number=i.InvoiceNumber,Origin=origin,Farm=farm.Name,
                        Date=i.InvoiceDate.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                        Status=i.IsDeleted?"Cancelled":i.Status.ToString(),Gross=i.GrossAmount,Expenses=i.TotalExpenses,
                        Zakat=i.ZakatAmount,Net=i.NetAmount,Paid=i.AmountPaid,Due=i.AmountDue,ExpectedRevision=revision};
                    // Persist the exact payload before sending. If the response
                    // is lost and a payment happens before retry, replay this
                    // payload first to recover the acknowledged revision.
                    packet=new(){Marker=change.Marker,Body=JsonSerializer.Serialize(row,Json)};
                    tx.Execute("INSERT INTO SalesSyncFlight(Destination,Number,Marker,Body) VALUES(?,?,?,?)",
                        target,change.Number,packet.Marker,packet.Body);
                });
                if(packet is null){await SetStateAsync(db,target,change,"rejected");continue;}
                try
                {
                    using var request=Request(HttpMethod.Put,c);
                    request.Headers.Add("X-Awad-Device",device);
                    request.Content=new StringContent(packet.Body,Encoding.UTF8,"application/json");
                    using var response=await Client.SendAsync(request,stop);
                    if(response.StatusCode==HttpStatusCode.Conflict)
                    { await SetStateAsync(db,target,change,"conflict",packet);continue; }
                    if(response.StatusCode==HttpStatusCode.BadRequest)
                    { await SetStateAsync(db,target,change,"rejected",packet);continue; }
                    if(!response.IsSuccessStatusCode)
                    { result="unavailable";break; }
                    var ack=await response.Content.ReadFromJsonAsync<Ack>(Json,stop);
                    if(ack is not { Revision:>0 }){result="unavailable";break;}
                    await db.RunInTransactionAsync(tx=>{
                        tx.Execute("""
                            INSERT INTO SalesSyncRevision(Destination,Number,Revision) VALUES(?,?,?)
                            ON CONFLICT(Destination,Number) DO UPDATE SET Revision=excluded.Revision
                            WHERE Revision<excluded.Revision
                            """,target,change.Number,ack.Revision);
                        tx.Execute("DELETE FROM SalesSyncFlight WHERE Destination=? AND Number=? AND Marker=?",target,change.Number,packet.Marker);
                        tx.Execute("DELETE FROM SalesSyncOutbox WHERE Destination=? AND Number=? AND Marker=?",target,change.Number,packet.Marker);
                    });
                }
                catch(OperationCanceledException) when(!stop.IsCancellationRequested){result="unavailable";break;}
                catch(HttpRequestException){result="unavailable";break;}
                catch(JsonException){result="unavailable";break;}
            }
            return await StatsAsync(db,target,result);
        }
        finally{Gate.Release();}
    }

    public static async Task RunAsync(SQLiteAsyncConnection db,CancellationToken stop)
    {
        while(!stop.IsCancellationRequested)
        {
            try{await SyncAsync(db,3,stop);}
            catch(OperationCanceledException) when(stop.IsCancellationRequested){return;}
            catch(Exception){ /* Publication never interrupts local operation. */ }
            try{await Task.Delay(TimeSpan.FromSeconds(24),stop);}
            catch(OperationCanceledException) when(stop.IsCancellationRequested){return;}
        }
    }
}
