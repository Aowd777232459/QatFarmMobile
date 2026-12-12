using Microsoft.Maui.Storage;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

namespace QatFarm.Mobile.Data;

public sealed class MobileDb
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SQLiteAsyncConnection? _db;
    private bool _initialized;
    private long _generation;
    private CancellationTokenSource? _archiveCancel;
    private Task? _archiveTask;
    public string DatabasePath {get;}=Path.Combine(FileSystem.AppDataDirectory, "QatFarmMobile.db3");
    public event Action? Replaced;

    // Financial operations share a gate with restore. A queued write must never
    // apply old screen state to a database that was replaced while it waited.
    public Task WriteAsync(Action<SQLiteConnection> apply) => MaintainAsync(db=>db.RunInTransactionAsync(apply));
    internal Task ReadSnapshotAsync(Action<SQLiteConnection> read) => MaintainAsync(db=>db.RunInTransactionAsync(read));

    public async Task MaintainAsync(Func<SQLiteAsyncConnection,Task> action)
    {
        var generation=Interlocked.Read(ref _generation);
        await _gate.WaitAsync();
        try
        {
            if(!_initialized)await OpenLockedAsync();
            if(generation!=Interlocked.Read(ref _generation))
                throw new InvalidOperationException("تغيرت قاعدة البيانات أثناء العملية. افتح الصفحة مجددًا ثم أعد المحاولة.");
            await action(_db!);
        }
        finally{_gate.Release();}
    }

    internal async Task ApplySyncAsync(Action<SQLiteConnection> apply)
    {
        var generation=Interlocked.Read(ref _generation);
        await InitializeAsync();
        await _gate.WaitAsync();
        try
        {
            if(generation!=Interlocked.Read(ref _generation))
                throw new InvalidOperationException("تغيرت قاعدة البيانات. ابدأ جلسة مزامنة جديدة.");
            await SavePrivateAsync(_db!,"sync");
            await _db!.RunInTransactionAsync(apply);
        }
        finally{_gate.Release();}
    }

    public async Task<SQLiteAsyncConnection> GetAsync()
    {
        await InitializeAsync();
        return _db ?? throw new InvalidOperationException("قاعدة البيانات غير متاحة.");
    }

    public async Task InitializeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_initialized) return;
            await OpenLockedAsync();
        }
        finally { _gate.Release(); }
    }

    private async Task OpenLockedAsync()
    {
        _db ??= new SQLiteAsyncConnection(DatabasePath,SQLiteOpenFlags.ReadWrite|SQLiteOpenFlags.Create|SQLiteOpenFlags.FullMutex);
        var version=await _db.ExecuteScalarAsync<int>("PRAGMA user_version");
        if(version>Integrity.Version)throw new InvalidDataException("يلزم إصدار أحدث من التطبيق.");
        if(version<Integrity.Version && await _db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AppUsers'")!=0)
            await SavePrivateAsync(_db, "upgrade",false);
        await _db.EnableWriteAheadLoggingAsync();
        try {await PrepareAsync(_db);}
        catch
        {
            await _db.CloseAsync();
            _db=null;
            throw;
        }
        _initialized=true;
        StartArchive();
    }

    private void StartArchive()
    {
        _archiveCancel=new CancellationTokenSource();
        _archiveTask=Task.WhenAll(LocalArchive.RunAsync(_db!,_archiveCancel.Token),AutoBackupAsync(_db!,_archiveCancel.Token));
    }

    private static Task PrepareAsync(SQLiteAsyncConnection db)=>db.RunInTransactionAsync(c=>
    {
        // Superseded sales-summary publishers must not run during local upgrades.
        // Their historical outbox rows stay intact; full financial sync owns the new path.
        c.Execute("DROP TRIGGER IF EXISTS SalesSyncInvoiceINSERT");
        c.Execute("DROP TRIGGER IF EXISTS SalesSyncInvoiceUPDATE");
        c.CreateTables(CreateFlags.None,
                typeof(AppUser), typeof(Farm), typeof(Customer), typeof(Creditor),
                typeof(CultivationExpenseType), typeof(CultivationExpense),
                typeof(CultivationDebtPayment), typeof(QatType), typeof(DailyExpenseType),
                typeof(SalesInvoice), typeof(SalesInvoiceItem), typeof(InvoiceExpense),
                typeof(CustomerPayment), typeof(AuditLog), typeof(SystemSetting),
                typeof(LedgerVoucher), typeof(FarmSettlementPolicy), typeof(FarmPartnerMovement));
        c.Execute("UPDATE SalesInvoices SET ZakatAfterExpenses=0 WHERE ZakatAfterExpenses IS NULL");
        Seed(c);
        LocalArchive.Install(c);
        Integrity.Financial(c);
        c.Execute($"PRAGMA user_version={Integrity.Version}");
    });

    private static void Seed(SQLiteConnection db)
    {
        if (db.Table<CultivationExpenseType>().Count() == 0)
        {
            foreach (var name in new[] {"السقي","أجور العمال","السم الحديدي","السماد","المبيدات","النقل","الصيانة","أخرى"})
                db.Insert(new CultivationExpenseType { Name = name });
        }

        if (db.Table<QatType>().Count() == 0)
        {
            foreach (var name in new[] {"أميال رقم واحد","أميال مخضر","بزغة مخضر","قات عادي","نوع آخر"})
                db.Insert(new QatType { Name = name });
        }

        // Add missing categories on both fresh and existing installations.
        var invoiceTypes = db.Table<DailyExpenseType>().ToList();
        foreach (var name in new[] {"عمال","نقل","سقي","تغليف","عمولة","أخرى",
            "السقي","أجور العمال","السماد","السماد الحديدي","السم الحديدي","المبيدات","الصيانة"})
        {
            if (!invoiceTypes.Any(x => x.Name == name))
                db.Insert(new DailyExpenseType { Name = name });
        }
    }

    private string Folder=>Path.Combine(Path.GetDirectoryName(DatabasePath)!,"snapshots");
    public string BackupError {get;private set;}="";
    public string[] Snapshots()=>Directory.Exists(Folder)
        ? Directory.GetFiles(Folder,"*.db3").OrderByDescending(File.GetLastWriteTimeUtc).ToArray() : [];

    private static async Task ValidateAsync(string path)
    {
        using var db=new SQLiteConnection(path,SQLiteOpenFlags.ReadOnly|SQLiteOpenFlags.FullMutex);
        await Task.Run(() => {Integrity.Schema(db); Integrity.Financial(db);});
    }

    private async Task<string> SavePrivateAsync(SQLiteAsyncConnection db,string reason,bool validate=true)
    {
        Directory.CreateDirectory(Folder);
        var name=reason=="daily" ? $"daily-{DateTime.Now:yyyyMMdd}" : $"{reason}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var path=Path.Combine(Folder,name+".db3");
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            await db.ExecuteAsync("VACUUM INTO ?",tmp);
            if(validate)await ValidateAsync(tmp);
            using(var file=new FileStream(tmp,FileMode.Open,FileAccess.ReadWrite,FileShare.Read))file.Flush(true);
            File.Move(tmp,path,true);
            foreach(var old in Snapshots().Where(x=>Path.GetFileName(x).StartsWith(reason+"-")).Skip(reason=="daily"?7:3))
                File.Delete(old);
            return path;
        }
        finally {File.Delete(tmp);}
    }

    private async Task AutoBackupAsync(SQLiteAsyncConnection db,CancellationToken stop)
    {
        long previous=-1;
        while(!stop.IsCancellationRequested)
        {
            try
            {
                var changes=await db.ExecuteScalarAsync<long>("SELECT total_changes()");
                if(changes!=previous && await db.Table<AppUser>().CountAsync()>0)
                {
                    await SavePrivateAsync(db,"daily");
                    previous=changes;
                    BackupError="";
                }
            }
            catch(Exception ex){BackupError=ex.Message;}
            try{await Task.Delay(TimeSpan.FromMinutes(5),stop);}
            catch(OperationCanceledException){break;}
        }
    }

    public async Task<string> CreateBackupSnapshotAsync()
    {
        await InitializeAsync();
        await _gate.WaitAsync();
        var path=Path.Combine(FileSystem.CacheDirectory,$"Awad-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db3");
        try
        {
            await _db!.ExecuteAsync("VACUUM INTO ?",path);
            await ValidateAsync(path);
            return path;
        }
        catch {File.Delete(path);throw;}
        finally {_gate.Release();}
    }

    public async Task CheckAsync()
    {
        await ReadSnapshotAsync(c=>{Integrity.Schema(c);Integrity.Financial(c);});
    }

    private async Task StopArchiveAsync()
    {
        _archiveCancel?.Cancel();
        if(_archiveTask!=null)await _archiveTask;
        _archiveCancel?.Dispose();
        _archiveCancel=null;
        _archiveTask=null;
    }

    // Migrate the untrusted copy in isolation. Only application-owned archive triggers
    // are regenerated, never execute SQL programs from an imported database.
    private static async Task StageAsync(string path)
    {
        var db=new SQLiteAsyncConnection(path,SQLiteOpenFlags.ReadWrite|SQLiteOpenFlags.FullMutex);
        try
        {
            await db.ExecuteAsync("PRAGMA trusted_schema=OFF");
            await db.RunInTransactionAsync(c=>{
                Integrity.Schema(c);
                if(c.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='view' OR sql LIKE 'CREATE VIRTUAL TABLE%'")!=0)
                    throw new InvalidDataException("ملف غير مدعوم.");
                foreach(var item in c.Query<Trigger>("SELECT name AS Name FROM sqlite_master WHERE type='trigger'"))
                {
                    if(!item.Name.StartsWith("Archive_",StringComparison.Ordinal) &&
                       item.Name is not ("SalesSyncInvoiceINSERT" or "SalesSyncInvoiceUPDATE"))
                        throw new InvalidDataException("مشغّل غير معتمد في الملف.");
                    c.Execute("DROP TRIGGER \""+item.Name.Replace("\"","\"\"")+"\"");
                }
            });
            await PrepareAsync(db);
            await db.RunInTransactionAsync(Integrity.Financial);
            await db.ExecuteScalarAsync<string>("PRAGMA journal_mode=DELETE");
        }
        finally{await db.CloseAsync();}
    }
    private sealed class Trigger { public string Name{get;set;}=""; }

    public async Task ReplaceDatabaseAsync(Stream source)
    {
        await InitializeAsync();
        var temp=DatabasePath+".import-"+Guid.NewGuid().ToString("N");
        var replaced=false;
        try
        {
            await using(var output=File.Create(temp)){await source.CopyToAsync(output);output.Flush(true);}
            await StageAsync(temp);
            await _gate.WaitAsync();
            try
            {
                await StopArchiveAsync();
                try
                {
                    var previous=await SavePrivateAsync(_db!,"restore",false);
                    if(await _db!.ExecuteScalarAsync<int>("PRAGMA wal_checkpoint(TRUNCATE)")!=0)
                        throw new IOException("قاعدة البيانات مشغولة. أعد المحاولة بعد انتهاء الحفظ.");
                    Interlocked.Increment(ref _generation);
                    await _db.CloseAsync();
                    _db=null;
                    _initialized=false;
                    foreach(var suffix in new[]{"-wal","-shm","-journal"})File.Delete(DatabasePath+suffix);
                    File.Move(temp,DatabasePath,true);
                    try {await OpenLockedAsync();replaced=true;}
                    catch
                    {
                        if(_db!=null)await _db.CloseAsync();
                        _db=null;
                        File.Copy(previous,temp,true);
                        foreach(var suffix in new[]{"-wal","-shm","-journal"})File.Delete(DatabasePath+suffix);
                        File.Move(temp,DatabasePath,true);
                        await OpenLockedAsync();
                        throw;
                    }
                }
                finally
                {
                    if(!_initialized)await OpenLockedAsync();
                    else if(_archiveTask==null)StartArchive();
                }
            }
            finally{_gate.Release();}
        }
        finally
        {
            foreach(var suffix in new[]{"","-wal","-shm","-journal"})File.Delete(temp+suffix);
            if(replaced)Replaced?.Invoke();
        }
    }
}
