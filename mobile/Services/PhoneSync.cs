using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using SQLite;

namespace QatFarm.Mobile.Services;

// A financial snapshot is independent of credentials, local preferences and device logs.
// A receiver accepts only the same dataset, an ancestor of the sender, or an empty store.
public static class PhoneSync
{
    public const int Port=46319;
    private const int MaxBytes=64*1024*1024;
    private const string HistoryKey="Awad.Sync.History.v1";
    private static readonly Type[] Tables=[
        typeof(Farm),typeof(Customer),typeof(Creditor),typeof(CultivationExpenseType),typeof(QatType),typeof(DailyExpenseType),
        typeof(CultivationExpense),typeof(CultivationDebtPayment),typeof(SalesInvoice),typeof(SalesInvoiceItem),
        typeof(InvoiceExpense),typeof(CustomerPayment),typeof(LedgerVoucher),typeof(FarmSettlementPolicy),typeof(FarmPartnerMovement)];
    private static readonly JsonSerializerOptions Options=new(){IgnoreReadOnlyProperties=true};
    private sealed record Export(int Version,JsonElement[][] Rows,string[] History);
    private static string Hash(JsonElement[][] tables)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(tables,Options)));
    private static JsonElement[][] Read(SQLiteConnection db)=>Tables.Select(type=>{
        var map=db.GetMapping(type);
        var records=db.Query(map,$"SELECT * FROM [{map.TableName}] ORDER BY [{map.PK!.Name}]");
        return records.Select(item=>JsonSerializer.SerializeToElement(item,type,Options)).ToArray();
    }).ToArray();

    private static void Remember(SQLiteConnection db,IEnumerable<string> states)=>
        db.InsertOrReplace(new SystemSetting{Key=HistoryKey,Value=JsonSerializer.Serialize(states.Distinct().TakeLast(256))});

    private static async Task<byte[]> Pack(SQLiteAsyncConnection db)
    {
        byte[] data=[];
        await db.RunInTransactionAsync(c=>{
            Integrity.Financial(c);
            var rows=Read(c);
            var history=JsonSerializer.Deserialize<string[]>(c.Find<SystemSetting>(HistoryKey)?.Value??"[]")!;
            var current=Hash(rows);
            Remember(c,history.Append(current));
            data=JsonSerializer.SerializeToUtf8Bytes(new Export(Integrity.Version,rows,history),Options);
        });
        if(data.Length>MaxBytes)throw new InvalidOperationException("تجاوزت البيانات حد المزامنة المحلية 64 ميغابايت.");
        return data;
    }

    private static void Import(SQLiteConnection c,Export incoming,AppUser owner)
    {
        if(incoming.Version!=Integrity.Version || incoming.Rows.Length!=Tables.Length)
            throw new InvalidDataException("استخدم الإصدار نفسه على الهاتفين.");
        var local=Read(c);
        var current=Hash(local);
        var next=Hash(incoming.Rows);
        if(current==next)return;
        var empty=local.Where((_,i)=>i is not (3 or 4 or 5)).All(table=>table.Length==0);
        if(!empty && !incoming.History.Contains(current))
            throw new InvalidDataException("تعارض بين الهاتفين. احتفظنا بالسجلات المحلية كاملة. أرسل من الهاتف الأحدث فقط إذا لم يتغير الآخر.");
        for(var n=0;n<Tables.Length;n++)
        {
            var type=Tables[n];
            var map=c.GetMapping(type);
            var pk=map.PK!;
            var prior=local[n].ToDictionary(x=>x.GetProperty(pk.PropertyName).ToString());
            var update="UPDATE ["+map.TableName+"] SET "+string.Join(",",map.Columns.Select(col=>$"[{col.Name}]=?"))+$" WHERE [{pk.Name}]=?";
            var insert="INSERT INTO ["+map.TableName+"] ("+string.Join(",",map.Columns.Select(col=>$"[{col.Name}]"))+
                ") VALUES ("+string.Join(",",map.Columns.Select(_=>"?"))+")";
            foreach(var row in incoming.Rows[n])
            {
                var item=row.Deserialize(type,Options)??throw new InvalidDataException();
                var id=pk.GetValue(item);
                var exists=prior.Remove(row.GetProperty(pk.PropertyName).ToString(),out var before);
                if(exists && before.GetRawText()==row.GetRawText())continue;
                var values=map.Columns.Select(col=>col.GetValue(item));
                if(exists)c.Execute(update,values.Append(id).ToArray());
                else c.Execute(insert,values.ToArray());
            }
            // Only replaced document lines are physically deleted by the app.
            if(prior.Count!=0 && type!=typeof(SalesInvoiceItem) && type!=typeof(InvoiceExpense))
                throw new InvalidDataException("رفضنا مزامنة قد تفقد سجلات محلية.");
            foreach(var key in prior.Keys)c.Execute($"DELETE FROM [{map.TableName}] WHERE [{pk.Name}]=?",key);
        }
        Integrity.Financial(c);
        if(Hash(Read(c))!=next)throw new InvalidDataException("تعذر مطابقة البيانات بعد النقل.");
        Remember(c,incoming.History.Append(next));
        c.Insert(new AuditLog{UserId=owner.Id,UserName=owner.FullName,Action="استلام مزامنة مشفّرة",EntityName="PhoneSync",EntityId=next});
    }

    public static string NewCode()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

    // Both devices contribute a fresh challenge. Direction-specific keys prevent
    // replaying a receipt as a request. No data is sent before proof of the pairing code.
    private static async Task<byte[]> Handshake(NetworkStream stream,string code,bool sender,CancellationToken token)
    {
        var secret=Convert.FromHexString(code.Replace(" ","").Replace("-",""));
        if(secret.Length!=12)throw new InvalidDataException("تحقق من رمز الربط.");
        var challenge=RandomNumberGenerator.GetBytes(32);
        await stream.WriteAsync(challenge,token);
        byte[] peer=new byte[32];
        await stream.ReadExactlyAsync(peer,token);
        var transcript=sender?challenge.Concat(peer):peer.Concat(challenge);
        return HMACSHA256.HashData(secret,transcript.ToArray());
    }

    private static async Task<byte[]> Frame(NetworkStream stream,byte[] key,byte direction,byte[]? send,CancellationToken token)
    {
        using var aes=new AesGcm(HMACSHA256.HashData(key,new byte[]{direction}),16);
        var header=new byte[32];
        if(send!=null)
        {
            BinaryPrimitives.WriteInt32BigEndian(header,send.Length);
            RandomNumberGenerator.Fill(header.AsSpan(4,12));
            var cipher=new byte[send.Length];
            aes.Encrypt(header.AsSpan(4,12),send,cipher,header.AsSpan(16,16),header.AsSpan(0,4));
            await stream.WriteAsync(header,token);
            await stream.WriteAsync(cipher,token);
            return [];
        }
        await stream.ReadExactlyAsync(header,token);
        int size=BinaryPrimitives.ReadInt32BigEndian(header);
        if(size<1||size>(direction==2?MaxBytes:1))throw new InvalidDataException("حجم الرسالة غير صالح.");
        var data=new byte[size];
        await stream.ReadExactlyAsync(data,token);
        var plain=new byte[size];
        aes.Decrypt(header.AsSpan(4,12),data,header.AsSpan(16,16),plain,header.AsSpan(0,4));
        return plain;
    }

    public static async Task SendAsync(MobileDb store,AppSession session,IPAddress address,string code,CancellationToken token)
    {
        if(!session.IsAdmin)throw new UnauthorizedAccessException();
        using var listener=new TcpListener(address,Port);
        listener.Start(1);
        using var phone=await listener.AcceptTcpClientAsync(token);
        using var stream=phone.GetStream();
        var key=await Handshake(stream,code,true,token);
        await Frame(stream,key,1,null,token);
        if(!session.IsAdmin)throw new UnauthorizedAccessException();
        var data=await Pack(await store.GetAsync());
        await Frame(stream,key,2,data,token);
        if((await Frame(stream,key,3,null,token))[0]!=1)throw new InvalidDataException("لم يعتمد الهاتف الآخر البيانات.");
    }

    public static async Task ReceiveAsync(MobileDb store,AppSession session,IPAddress address,string code,CancellationToken token)
    {
        if(!session.IsAdmin)throw new UnauthorizedAccessException();
        using var phone=new TcpClient();
        await phone.ConnectAsync(address,Port,token);
        using var stream=phone.GetStream();
        var key=await Handshake(stream,code,false,token);
        await Frame(stream,key,1,[1],token);
        var data=await Frame(stream,key,2,null,token);
        var incoming=JsonSerializer.Deserialize<Export>(data,Options)??throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        await store.ApplySyncAsync(c=>{
            token.ThrowIfCancellationRequested();
            if(!session.IsAdmin)throw new UnauthorizedAccessException();
            Import(c,incoming,session.CurrentUser!);
        });
        await Frame(stream,key,3,[1],token);
    }
}
