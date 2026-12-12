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
    private CancellationTokenSource? _archiveCancel;
    private Task? _archiveTask;
    public string DatabasePath => Path.Combine(FileSystem.AppDataDirectory, "QatFarmMobile.db3");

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
            _db ??= new SQLiteAsyncConnection(DatabasePath,
                SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache);
            await _db.EnableWriteAheadLoggingAsync();
            await _db.CreateTablesAsync(CreateFlags.None,
                typeof(AppUser), typeof(Farm), typeof(Customer), typeof(Creditor),
                typeof(CultivationExpenseType), typeof(CultivationExpense),
                typeof(CultivationDebtPayment), typeof(QatType), typeof(DailyExpenseType),
                typeof(SalesInvoice), typeof(SalesInvoiceItem), typeof(InvoiceExpense),
                typeof(CustomerPayment), typeof(AuditLog), typeof(SystemSetting),
                typeof(LedgerVoucher), typeof(FarmSettlementPolicy), typeof(FarmPartnerMovement));
            await SeedAsync(_db);
            await LocalArchive.InstallAsync(_db);
            _archiveCancel = new CancellationTokenSource();
            _archiveTask = LocalArchive.RunAsync(_db, _archiveCancel.Token);
            _initialized = true;
        }
        finally { _gate.Release(); }
    }

    private static async Task SeedAsync(SQLiteAsyncConnection db)
    {
        if (await db.Table<AppUser>().CountAsync() == 0)
        {
            var (hash, salt) = PasswordHasher.HashPassword("Qat@2026#ChangeMe");
            await db.InsertAsync(new AppUser
            {
                FullName = "عبد الملك عواد",
                Email = "abdulmalik.awad@qat.local",
                PasswordHash = hash, PasswordSalt = salt,
                Role = UserRole.Administrator, IsActive = true
            });
        }

        if (await db.Table<CultivationExpenseType>().CountAsync() == 0)
        {
            foreach (var name in new[] {"السقي","أجور العمال","السم الحديدي","السماد","المبيدات","النقل","الصيانة","أخرى"})
                await db.InsertAsync(new CultivationExpenseType { Name = name });
        }

        if (await db.Table<QatType>().CountAsync() == 0)
        {
            foreach (var name in new[] {"أميال رقم واحد","أميال مخضر","بزغة مخضر","قات عادي","نوع آخر"})
                await db.InsertAsync(new QatType { Name = name });
        }

        if (await db.Table<DailyExpenseType>().CountAsync() == 0)
        {
            foreach (var name in new[] {"عمال","نقل","سقي","تغليف","عمولة","أخرى"})
                await db.InsertAsync(new DailyExpenseType { Name = name });
        }
    }

    public async Task CheckpointAsync()
    {
        var db = await GetAsync();
        await db.ExecuteAsync("PRAGMA wal_checkpoint(FULL);");
    }

    public async Task<string> CreateBackupSnapshotAsync()
    {
        var db=await GetAsync();
        var path=Path.Combine(FileSystem.CacheDirectory,$"QatFarmBackup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db3");
        await db.ExecuteAsync("VACUUM INTO ?",path);
        await ValidateBackupAsync(path);
        return path;
    }

    private static async Task ValidateBackupAsync(string path)
    {
        var check=new SQLiteAsyncConnection(path,SQLiteOpenFlags.ReadOnly);
        try
        {
            if(await check.ExecuteScalarAsync<string>("PRAGMA integrity_check")!="ok")
                throw new InvalidDataException("ملف النسخة الاحتياطية تالف.");
            foreach(var table in new[]{"AppUsers","Farms","Customers","Creditors","SalesInvoices","SalesInvoiceItems",
                "InvoiceExpenses","CultivationExpenses","CustomerPayments","CultivationDebtPayments"})
            {
                if(await check.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?",table)!=1)
                    throw new InvalidDataException("النسخة لا تنتمي إلى قاعدة بيانات المزرعة المعتمدة: "+table);
            }
            if(await check.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AppUsers WHERE Role=0 AND IsActive=1 AND IsDeleted=0")==0)
                throw new InvalidDataException("النسخة لا تحتوي مديرًا نشطًا.");
        }
        finally{await check.CloseAsync();}
    }

    private async Task StopArchiveAsync()
    {
        _archiveCancel?.Cancel();
        if(_archiveTask is not null)await _archiveTask;
        _archiveCancel?.Dispose();_archiveCancel=null;_archiveTask=null;
    }

    private void RemoveSidecars()
    {
        foreach(var suffix in new[]{"-wal","-shm","-journal"})
            if(File.Exists(DatabasePath+suffix))File.Delete(DatabasePath+suffix);
    }

    public async Task ReplaceDatabaseAsync(Stream source)
    {
        await InitializeAsync();
        var temp=DatabasePath+".import-"+Guid.NewGuid().ToString("N");
        var previous=DatabasePath+".before-import-"+Guid.NewGuid().ToString("N");
        bool replaced=false, savedPrevious=false;
        try
        {
            await using(var output=File.Create(temp))await source.CopyToAsync(output);
            await ValidateBackupAsync(temp);
            await _gate.WaitAsync();
            try
            {
                await StopArchiveAsync();
                if(_db is null)throw new InvalidOperationException("تعذر فتح قاعدة البيانات الحالية.");
                await _db.ExecuteAsync("VACUUM INTO ?",previous);
                savedPrevious=true;
                await _db.CloseAsync();_db=null;_initialized=false;
                RemoveSidecars();
                File.Move(temp,DatabasePath,true);
                replaced=true;
            }
            finally{_gate.Release();}
            await InitializeAsync();
        }
        catch
        {
            if(savedPrevious)
            {
                await _gate.WaitAsync();
                try
                {
                    await StopArchiveAsync();
                    if(_db is not null){await _db.CloseAsync();_db=null;}
                    _initialized=false;
                    RemoveSidecars();
                    File.Copy(previous,DatabasePath,true);
                }
                finally{_gate.Release();}
                await InitializeAsync();
            }
            else if(!replaced && _initialized && _archiveTask is null && _db is not null)
            {
                _archiveCancel=new CancellationTokenSource();
                _archiveTask=LocalArchive.RunAsync(_db,_archiveCancel.Token);
            }
            throw;
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
}
