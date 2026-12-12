using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

internal static class SyncArchiveSafety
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

    private static void Invalid(Action operation,string message)
    {
        try{operation();}
        catch(InvalidDataException){return;}
        throw new Exception(message);
    }

    public static async Task RunAsync(MobileDb source,AppSession session)
    {
        await PhoneSync.ExportSnapshotAsync(source);
        var packet=await PhoneSync.ExportSnapshotAsync(source);
        var baseline=JsonNode.Parse(packet)!.AsObject();
        var originalRows=baseline["Rows"]!.ToJsonString();
        var connection=await source.GetAsync();
        var pending=await LocalArchive.PendingAsync(connection);
        var users=await connection.Table<AppUser>().ToListAsync();

        async Task RejectPacket(Action<JsonObject> change)
        {
            var bad=baseline.DeepClone().AsObject();
            change(bad);
            var bytes=Encoding.UTF8.GetBytes(bad.ToJsonString());
            await Invalid(()=>source.ApplySyncAsync(db=>PhoneSync.ImportSnapshot(db,bytes,session.CurrentUser!)),
                "Malformed sync payload accepted");
            var after=JsonNode.Parse(await PhoneSync.ExportSnapshotAsync(source))!;
            Assert(after["Rows"]!.ToJsonString()==originalRows,"Rejected sync changed financial data");
            Assert(await LocalArchive.PendingAsync(await source.GetAsync())==pending,"Rejected sync left archive events");
        }

        await RejectPacket(data=>data["Rows"]![0]!.AsArray().Add(data["Rows"]![0]![0]!.DeepClone()));
        await RejectPacket(data=>data["Rows"]![0]![0]!.AsObject().Remove("CreatedAt"));
        await RejectPacket(data=>data["Rows"]![0]![0]!["PasswordHash"]="must-not-cross-devices");
        await RejectPacket(data=>data["Rows"]![0]=null);
        await RejectPacket(data=>data["History"]=new JsonArray("invalid-history"));
        await RejectPacket(data=>data["Version"]=Integrity.Version+1);
        await RejectPacket(data=>data["Unrecognized"]="reject");
        // Fail at the final accounting checks after an earlier row was changed:
        // the transaction must undo both the change and its archive trigger.
        await RejectPacket(data=>
        {
            data["Rows"]![0]![0]!["Name"]="must roll back";
            data["Rows"]![9]![0]!["Quantity"]=0;
        });

        var nowUsers=await (await source.GetAsync()).Table<AppUser>().ToListAsync();
        Assert(users.Count==nowUsers.Count && users.Zip(nowUsers).All(pair=>pair.First.Email==pair.Second.Email &&
            pair.First.PasswordHash==pair.Second.PasswordHash),"Sync changed local credentials");
        using(var cancelled=new CancellationTokenSource())
        {
            cancelled.Cancel();
            try
            {
                await PhoneSync.ExportSnapshotAsync(source,cancelled.Token);
                throw new Exception("Cancelled snapshot was exported");
            }
            catch(OperationCanceledException){ }
        }
        await Invalid(()=>PhoneSync.SendAsync(source,session,IPAddress.Loopback,"bad",CancellationToken.None),"Sender accepted bad pairing code");
        await Invalid(async()=>{await PhoneSync.ReceiveAsync(source,session,IPAddress.Loopback,"bad",CancellationToken.None);},"Receiver accepted bad pairing code");

        var ownerId=session.CurrentUser!.Id;
        await source.WriteAsync(db=>db.Execute("UPDATE AppUsers SET IsActive=0 WHERE Id=?",ownerId));
        try
        {
            try
            {
                await PhoneSync.ExportSnapshotAsync(source,session:session);
                throw new Exception("A disabled cached administrator exported financial data");
            }
            catch(UnauthorizedAccessException){ }
        }
        finally{await source.WriteAsync(db=>db.Execute("UPDATE AppUsers SET IsActive=1 WHERE Id=?",ownerId));}

        using(var archive=new SQLiteConnection(":memory:"))
        {
            archive.CreateTable<Farm>();
            archive.Execute("ALTER TABLE Farms ADD COLUMN PrivateCredential TEXT");
            archive.Insert(new Farm{Name="Archive fixture"});
            archive.Execute("UPDATE Farms SET PrivateCredential='private-fixture-value'");
            archive.RunInTransaction(()=>LocalArchive.Install(archive));
            var actual=archive.Query<ArchiveEvent>("SELECT * FROM ArchiveEvents").Single();
            Assert(!actual.NewJson!.Contains("PrivateCredential",StringComparison.Ordinal) &&
                !actual.NewJson.Contains("private-fixture-value",StringComparison.Ordinal),"Unknown columns leaked into archive");
            LocalArchive.ValidateEvent(archive,actual);

            ArchiveEvent Event(string table,string json)=>new()
            {
                EventId=Guid.NewGuid().ToString("N"),TableName=table,ActionName="INSERT",
                OccurredUtc="2026-12-12T12:00:00.000Z",NewJson=json
            };
            Invalid(()=>LocalArchive.ValidateEvent(archive,Event("AppUsers","{\"Id\":1,\"PasswordHash\":\"secret\"}")),"Credential archive event accepted");
            Invalid(()=>LocalArchive.ValidateEvent(archive,Event("Farms","{\"Id\":1,\"PasswordHash\":\"secret\"}")),"Unknown archive field accepted");
            Invalid(()=>LocalArchive.ValidateEvent(archive,Event("Farms","{\"Id\":1,\"Name\":\"one\",\"Name\":\"two\"}")),"Duplicate archive field accepted");
            Invalid(()=>LocalArchive.ValidateEvent(archive,Event("Farms","{\"Id\":1,\"Notes\":{\"hidden\":\"value\"}}")),"Nested archive object accepted");
        }
        Console.WriteLine("PASS strict sync payloads, rollback, cancellation, pairing validation and private archive allow-list");
    }
}
