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
    private bool _restartRequired;
    public string RestoreWarning { get; private set; } = "";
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
            if (_restartRequired)
                throw new InvalidOperationException("تم تجهيز الاستعادة. أغلق التطبيق تمامًا ثم افتحه لتطبيقها.");
            if (_initialized) return;
            var recovery=new DatabaseRecovery(DatabasePath);
            try { await recovery.ApplyAsync(); }
            catch(Exception)
            {
                // Recoverable failures leave the original ledger intact. If
                // recovery itself could not complete, never open an ambiguous file.
                if(recovery.HasPending || !File.Exists(DatabasePath)) throw;
                RestoreWarning="تعذرت الاستعادة؛ بقيت بياناتك الحالية كما هي.";
            }
            _db ??= new SQLiteAsyncConnection(DatabasePath,
                SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache);
            await _db.EnableWriteAheadLoggingAsync();
            await PrepareSchemaAsync(_db);
            _archiveCancel = new CancellationTokenSource();
            _archiveTask = LocalArchive.RunAsync(_db, _archiveCancel.Token);
            _ = SalesNetwork.RunAsync(_db, _archiveCancel.Token);
            _initialized = true;
        }
        finally { _gate.Release(); }
    }

    private static async Task PrepareSchemaAsync(SQLiteAsyncConnection db)
    {
        await db.CreateTablesAsync(CreateFlags.None,
            typeof(AppUser), typeof(Farm), typeof(Customer), typeof(Creditor),
            typeof(CultivationExpenseType), typeof(CultivationExpense), typeof(CultivationDebtPayment),
            typeof(QatType), typeof(DailyExpenseType), typeof(SalesInvoice), typeof(SalesInvoiceItem),
            typeof(InvoiceExpense), typeof(CustomerPayment), typeof(AuditLog), typeof(SystemSetting),
            typeof(LedgerVoucher), typeof(FarmSettlementPolicy), typeof(FarmPartnerMovement));
        await SeedAsync(db);
        await LocalArchive.InstallAsync(db);
        await SalesNetwork.InstallAsync(db);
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
        await InitializeAsync();
        await _gate.WaitAsync();
        string? path=null;
        try
        {
            if(_restartRequired || _db is null)
                throw new InvalidOperationException("أعد تشغيل التطبيق قبل إنشاء نسخة احتياطية.");
            path=Path.Combine(FileSystem.CacheDirectory,$"AwadSoftBackup-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db3");
            await _db.ExecuteAsync("VACUUM INTO ?",path);
            await DatabaseRecovery.ValidateAsync(path);
            return path;
        }
        catch { if(path is not null && File.Exists(path)) File.Delete(path); throw; }
        finally { _gate.Release(); }
    }

    public async Task ReplaceDatabaseAsync(Stream source)
    {
        await InitializeAsync();
        await _gate.WaitAsync();
        try
        {
            if(_restartRequired) throw new InvalidOperationException("الاستعادة جاهزة بالفعل؛ أعد تشغيل التطبيق.");
            // Upgrade and inspect the isolated file first. No schema change or
            // file replacement touches the currently open ledger.
            await new DatabaseRecovery(DatabasePath).StageAsync(source,async path=>{
                await DatabaseRecovery.ValidateAsync(path);
                var candidate=new SQLiteAsyncConnection(path,SQLiteOpenFlags.ReadWrite);
                try
                {
                    await candidate.ExecuteScalarAsync<string>("PRAGMA journal_mode=DELETE");
                    await PrepareSchemaAsync(candidate);
                }
                finally { await candidate.CloseAsync(); }
                DatabaseRecovery.RemoveIdleSidecars(path);
            });
            _restartRequired=true;
            _archiveCancel?.Cancel();
        }
        finally { _gate.Release(); }
    }
}
