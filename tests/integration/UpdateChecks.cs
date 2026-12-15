using System.Net;
using System.Security.Cryptography;
using System.Text;
using QatFarm.Mobile.Services;

internal static class UpdateChecks
{
    private sealed class FakeServer : HttpMessageHandler
    {
        internal byte[] Body = [];
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            var uri = message.RequestUri!;
            Check(uri.Scheme == "https" && uri.Host == "raw.githubusercontent.com" &&
                  uri.AbsolutePath is "/Aowd777232459/QatFarmMobile/awad-updates/latest.json"
                    or "/Aowd777232459/QatFarmMobile/awad-updates/AwadPlus315.apk" &&
                  uri.Query.Length == 0 && message.Content is null, "unexpected request");
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {Content = new ByteArrayContent(Body)});
        }
    }
    private sealed class Meter : IProgress<int>
    {
        public int Value;
        public void Report(int value) => Value = value;
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("App update: " + label);
    }
    static async Task Reject<T>(Func<Task> f) where T : Exception
    {
        try { await f(); } catch (T) { return; }
        throw new Exception("App update accepted invalid data");
    }
    public static async Task RunAsync()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        using var server = new FakeServer();
        using var http = new HttpClient(server);
        var feed = new UpdateFeed(http);
        var meter = new Meter();
        var apk = RandomNumberGenerator.GetBytes(UpdateFeed.BlockSize + 31);
        var hash = Convert.ToHexString(SHA256.HashData(apk));
        var json = $$"""{"package":"com.awadsoft.farms","build":315,"version":"3.1.4","format":"apk","bytes":{{apk.Length}},"sha256":"{{hash}}"}""";
        try
        {
            foreach(var bad in new[]{json.Replace("farms","wrong"),json.Replace(hash,"BAD"),json.Replace("3.1.4","../"),json.Replace("315,", "0,"),json.Replace("\"apk\"", "\"exe\""),json+new string(' ',4096)})
            {
                server.Body=Encoding.UTF8.GetBytes(bad);
                await Reject<InvalidDataException>(()=>feed.CheckAsync(314, default));
            }
            server.Body=Encoding.UTF8.GetBytes(json);
            Check(await feed.CheckAsync(315, default)==null && await feed.CheckAsync(316, default)==null,"reinstall or downgrade");
            var r=await feed.CheckAsync(314,default) ?? throw new Exception("no update");
            Check(r.Build==315 && r.Version=="3.1.4","version");
            r.CheckIdentity(AppRelease.Package,315,r.Version,AppRelease.Certificate,314);
            foreach(var (pkg,code,version,cert,installed) in new[]{
                ("other",315,r.Version,AppRelease.Certificate,314), (AppRelease.Package,314,r.Version,AppRelease.Certificate,314),
                (AppRelease.Package,315,"9.1",AppRelease.Certificate,314), (AppRelease.Package,315,r.Version,"BAD",314),
                (AppRelease.Package,315,r.Version,AppRelease.Certificate,315)})
                await Reject<InvalidDataException>(()=>{r.CheckIdentity(pkg,code,version,cert,installed);return Task.CompletedTask;});
            server.Body=apk[..100];
            await Reject<InvalidDataException>(()=>feed.DownloadAsync(r,314,dir,meter,default));
            server.Body=new byte[apk.Length];
            await Reject<InvalidDataException>(()=>feed.DownloadAsync(r,314,dir,meter,default));
            Check(!Directory.EnumerateFiles(dir).Any(),"partial file");
            server.Body=apk;
            await Reject<OperationCanceledException>(()=>feed.DownloadAsync(r,314,dir,meter,new CancellationToken(true)));
            await Reject<InvalidDataException>(()=>feed.DownloadAsync(r,315,dir,meter,default));
            var path=await feed.DownloadAsync(r,314,dir,meter,default);
            Check(File.ReadAllBytes(path).SequenceEqual(apk) && meter.Value==100,"bytes or progress");
            var requests=server.Requests;
            await feed.DownloadAsync(r,314,dir,meter,default);
            Check(requests==server.Requests,"repeat download after permission");
            File.WriteAllBytes(path,new byte[apk.Length]);
            await feed.DownloadAsync(r,314,dir,meter,default);
            Check(requests+1==server.Requests && File.ReadAllBytes(path).SequenceEqual(apk),"damaged cache");
            var enc = r with {Encrypted=true};
            using var cipher=new AesGcm(RandomNumberGenerator.GetBytes(32),16);
            using var wire=new MemoryStream();
            for(int i=0, offset=0; offset<apk.Length; ++i,offset+=UpdateFeed.BlockSize)
            {
                var n=Math.Min(UpdateFeed.BlockSize,apk.Length-offset);
                var nonce=RandomNumberGenerator.GetBytes(12);
                var block=new byte[n];
                var tag=new byte[16];
                var context=new byte[8];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(context,315);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(context.AsSpan(4),i);
                cipher.Encrypt(nonce,apk.AsSpan(offset,n),block,tag,context);
                wire.Write(nonce); wire.Write(block); wire.Write(tag);
            }
            var payload=wire.ToArray();
            using var decoded=new MemoryStream();
            await UpdateFeed.CopyAsync(new MemoryStream(payload),decoded,enc,cipher,meter,default);
            Check(decoded.ToArray().SequenceEqual(apk),"private channel");
            await Reject<InvalidDataException>(()=>UpdateFeed.CopyAsync(new MemoryStream([..payload,1]),Stream.Null,enc,cipher,meter,default));
            await Reject<EndOfStreamException>(()=>UpdateFeed.CopyAsync(new MemoryStream(payload[..^1]),Stream.Null,enc,cipher,meter,default));
            payload[^1]^=1;
            await Reject<CryptographicException>(()=>UpdateFeed.CopyAsync(new MemoryStream(payload),Stream.Null,enc,cipher,meter,default));
            Console.WriteLine("PASS updater identity, integrity, private delivery, cancellation, cache, version and downgrade");
        }
        finally {Directory.Delete(dir,true);}
    }
}
