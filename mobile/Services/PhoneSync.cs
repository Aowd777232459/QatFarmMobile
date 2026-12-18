using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private static readonly JsonSerializerOptions Options=new()
    {
        IgnoreReadOnlyProperties=true,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow
    };
    private sealed record Export(int Version,JsonElement[][] Rows,string[] History);
    public readonly record struct ReceiveResult(bool ConfirmationSent);
    private static string Hash(JsonElement[][] tables)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(tables,Options)));
    internal static string FinancialState(SQLiteConnection db)=>Hash(Read(db));
    private static JsonElement[][] Read(SQLiteConnection db)=>Tables.Select(type=>{
        var map=db.GetMapping(type);
        var records=db.Query(map,$"SELECT * FROM [{map.TableName}] ORDER BY [{map.PK!.Name}]");
        return records.Select(item=>JsonSerializer.SerializeToElement(item,type,Options)).ToArray();
    }).ToArray();

    private static void Remember(SQLiteConnection db,IEnumerable<string> states)=>
        db.InsertOrReplace(new SystemSetting{Key=HistoryKey,Value=JsonSerializer.Serialize(states.Distinct(StringComparer.Ordinal).TakeLast(256))});

    private static bool IsState(string? value)=>value is {Length:64} && value.All(ch=>ch is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static string[] History(SQLiteConnection db)
    {
        try
        {
            var values=JsonSerializer.Deserialize<string[]>(db.Find<SystemSetting>(HistoryKey)?.Value??"[]");
            if(values is null || values.Length>256 || values.Any(value=>!IsState(value)))throw new JsonException();
            return values;
        }
        catch(JsonException ex){throw new InvalidDataException("سجل المزامنة غير صالح. بقيت البيانات المالية محفوظة.",ex);}
    }

    internal static async Task<byte[]> ExportSnapshotAsync(MobileDb store,CancellationToken token=default,AppSession? session=null)
    {
        byte[] data=[];
        await store.ReadSnapshotAsync(c=>{
            token.ThrowIfCancellationRequested();
            session?.RequireAdministrator(c);
            Integrity.Financial(c);
            var rows=Read(c);
            var history=History(c);
            var current=Hash(rows);
            data=JsonSerializer.SerializeToUtf8Bytes(new Export(Integrity.Version,rows,history),Options);
            if(data.Length>MaxBytes)throw new InvalidOperationException("تجاوزت البيانات حد المزامنة المحلية 64 ميغابايت.");
            token.ThrowIfCancellationRequested();
            Remember(c,history.Append(current));
        });
        return data;
    }

    // Check the complete wire contract before touching a row. In particular, a
    // missing CreatedAt must not silently become DateTime.Now during deserialization.
    private static object[][] Validate(SQLiteConnection c,Export incoming)
    {
        if(incoming.Version!=Integrity.Version || incoming.Rows is null || incoming.Rows.Length!=Tables.Length)
            throw new InvalidDataException("استخدم الإصدار نفسه على الهاتفين.");
        if(incoming.History is null || incoming.History.Length>256 || incoming.History.Any(value=>!IsState(value)))
            throw new InvalidDataException("سجل المزامنة الوارد غير صالح.");
        var records=new object[Tables.Length][];
        for(var n=0;n<Tables.Length;n++)
        {
            var type=Tables[n];
            var map=c.GetMapping(type);
            var columns=map.Columns.Select(column=>column.PropertyName).ToHashSet(StringComparer.Ordinal);
            var rows=incoming.Rows[n]??throw new InvalidDataException("جدول مفقود من المزامنة.");
            var keys=new HashSet<string>(StringComparer.Ordinal);
            records[n]=new object[rows.Length];
            for(var r=0;r<rows.Length;r++)
            {
                var row=rows[r];
                if(row.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("سجل مزامنة غير صالح.");
                var properties=row.EnumerateObject().Select(property=>property.Name).ToArray();
                if(properties.Length!=columns.Count || !columns.SetEquals(properties))
                    throw new InvalidDataException("حقول سجل المزامنة غير مكتملة أو مكررة.");
                var item=row.Deserialize(type,Options)??throw new InvalidDataException("سجل مزامنة فارغ.");
                var id=map.PK!.GetValue(item);
                if(id is long number && number<=0 || id is string text && (string.IsNullOrWhiteSpace(text)||text.Length>128) || id is null)
                    throw new InvalidDataException("معرّف سجل المزامنة غير صالح.");
                if(!keys.Add(row.GetProperty(map.PK.PropertyName).ToString()))
                    throw new InvalidDataException("تحتوي المزامنة معرّفات سجلات مكررة.");
                records[n][r]=item;
            }
        }
        return records;
    }

    internal static void ImportSnapshot(SQLiteConnection c,byte[] data,AppUser owner)
    {
        if(data.Length is <1 or >MaxBytes)throw new InvalidDataException("حجم المزامنة غير صالح.");
        try
        {
            var incoming=JsonSerializer.Deserialize<Export>(data,Options)??throw new InvalidDataException("رسالة مزامنة فارغة.");
            var records=Validate(c,incoming);
            Import(c,incoming,records,owner);
        }
        catch(JsonException ex){throw new InvalidDataException("تعذر قراءة بيانات المزامنة؛ لم يتم تعديل السجلات.",ex);}
    }

    private static void Import(SQLiteConnection c,Export incoming,object[][] records,AppUser owner)
    {
        var local=Read(c);
        var current=Hash(local);
        var next=Hash(incoming.Rows);
        var history=History(c);
        if(current==next)
        {
            Remember(c,history.Concat(incoming.History).Append(next));
            return;
        }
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
            for(var r=0;r<incoming.Rows[n].Length;r++)
            {
                var row=incoming.Rows[n][r];
                var item=records[n][r];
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
        Remember(c,history.Concat(incoming.History).Append(next));
        c.Insert(new AuditLog{UserId=owner.Id,UserName=owner.FullName,Action="استلام مزامنة مشفّرة",EntityName="PhoneSync",EntityId=next});
    }

    public static string NewCode()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

    private static byte[] PairingSecret(string code)
    {
        if(string.IsNullOrWhiteSpace(code)||code.Length>64)throw new InvalidDataException("أدخل رمز الربط الظاهر على الهاتف المرسل.");
        try
        {
            var secret=Convert.FromHexString(code.Replace(" ","").Replace("-",""));
            if(secret.Length==12)return secret;
            CryptographicOperations.ZeroMemory(secret);
        }
        catch(FormatException){ }
        throw new InvalidDataException("رمز الربط يتكون من 24 حرفًا ورقمًا. تحقق منه وأعد المحاولة.");
    }

    // Both devices contribute a fresh challenge. Direction-specific keys prevent
    // replaying a receipt as a request. No data is sent before proof of the pairing code.
    private static async Task<byte[]> Handshake(NetworkStream stream,byte[] secret,bool sender,CancellationToken token)
    {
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
        var secret=PairingSecret(code);
        byte[]? key=null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        token=timeout.Token;
        try
        {
            using var listener=new TcpListener(address,Port);
            listener.Start(1);
            using var phone=await listener.AcceptTcpClientAsync(token);
            using var stream=phone.GetStream();
            key=await Handshake(stream,secret,true,token);
            if((await Frame(stream,key,1,null,token))[0]!=1)
                throw new InvalidDataException("لم يؤكد الهاتف الآخر الاستعداد للاستلام.");
            if(!session.IsAdmin)throw new UnauthorizedAccessException();
            var data=await ExportSnapshotAsync(store,token,session);
            if(!session.IsAdmin)throw new UnauthorizedAccessException();
            await Frame(stream,key,2,data,token);
            if((await Frame(stream,key,3,null,token))[0]!=1)throw new InvalidDataException("لم يعتمد الهاتف الآخر البيانات.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if(key is not null)CryptographicOperations.ZeroMemory(key);
        }
    }

    public static async Task<ReceiveResult> ReceiveAsync(MobileDb store,AppSession session,IPAddress address,string code,CancellationToken token)
    {
        if(!session.IsAdmin)throw new UnauthorizedAccessException();
        var secret=PairingSecret(code);
        byte[]? key=null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        token=timeout.Token;
        try
        {
            using var phone=new TcpClient();
            await phone.ConnectAsync(address,Port,token);
            using var stream=phone.GetStream();
            key=await Handshake(stream,secret,false,token);
            await Frame(stream,key,1,[1],token);
            var data=await Frame(stream,key,2,null,token);
            token.ThrowIfCancellationRequested();
            await store.ApplySyncAsync(c=>{
                token.ThrowIfCancellationRequested();
                session.RequireAdministrator(c);
                ImportSnapshot(c,data,session.CurrentUser!);
                token.ThrowIfCancellationRequested();
            });
            // The transaction is committed now. A lost acknowledgement must not be
            // described on the receiving phone as a failed or cancelled import.
            try
            {
                using var confirmation=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Frame(stream,key,3,[1],confirmation.Token);
                return new(true);
            }
            catch(Exception ex) when(ex is IOException or SocketException or OperationCanceledException)
            {
                return new(false);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if(key is not null)CryptographicOperations.ZeroMemory(key);
        }
    }
}
