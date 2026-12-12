using SQLite;

namespace QatFarm.Mobile.Data;

// Only called with MobileDb's gate held. The pending file is committed by a
// same-directory rename and is consumed only before the live database opens.
internal sealed class DatabaseRecovery(string livePath)
{
    internal string PendingPath => livePath+".restore-ready";
    internal string PreviousPath => livePath+".previous-restore";
    private string RollbackPath => livePath+".restore-rollback";
    internal bool HasPending => File.Exists(PendingPath);

    internal async Task StageAsync(Stream source, Func<string,Task> prepare)
    {
        var work=livePath+".restore-stage-"+Guid.NewGuid().ToString("N");
        try
        {
            await WriteFileAsync(source,work);
            await prepare(work);
            await ValidateAsync(work);
            File.Move(work,PendingPath,true);
        }
        finally { Cleanup(work); }
    }

    internal async Task ApplyAsync(Func<string,Task>? validateCandidate=null)
    {
        validateCandidate??=ValidateAsync;
        if(!HasPending)
        {
            // A process may stop between finishing the swap and moving its
            // rollback image out of the in-flight location.
            if(File.Exists(RollbackPath)) File.Move(RollbackPath,PreviousPath,true);
            return;
        }

        var install=livePath+".restore-install-"+Guid.NewGuid().ToString("N");
        var save=livePath+".restore-save-"+Guid.NewGuid().ToString("N");
        var replaced=false;
        var hadCurrent=File.Exists(livePath);
        try
        {
            await validateCandidate(PendingPath);
            await CopyFileAsync(PendingPath,install);
            if(hadCurrent)
            {
                // Do not overwrite the rollback if an interrupted restore is
                // being resumed. It contains the pre-restore live ledger.
                if(!File.Exists(RollbackPath))
                {
                    var current=new SQLiteAsyncConnection(livePath,SQLiteOpenFlags.ReadWrite);
                    try
                    {
                        await current.ExecuteAsync("VACUUM INTO ?",save);
                        var checkpoint=await current.QueryAsync<WalCheckpoint>("PRAGMA wal_checkpoint(TRUNCATE)");
                        if(checkpoint.Count!=1 || checkpoint[0].busy!=0)
                            throw new IOException("تعذر إغلاق سجل الكتابة بأمان. لم تُستبدل البيانات الحالية.");
                    }
                    finally { await current.CloseAsync(); }
                    await ValidateAsync(save);
                    File.Move(save,RollbackPath);
                }

                // Cold startup is the only place a replacement is attempted.
                // Never delete a nonempty write-ahead log or rollback journal.
                RemoveIdleSidecars(livePath);
            }
            File.Move(install,livePath,true);
            replaced=true;
            await validateCandidate(livePath);
            File.Delete(PendingPath);
        }
        catch
        {
            // If the prior process died after swapping, the active file may
            // already be the candidate; preserve the pre-restore image instead.
            if(File.Exists(RollbackPath))
            {
                var undo=livePath+".restore-undo-"+Guid.NewGuid().ToString("N");
                try
                {
                    await ValidateAsync(RollbackPath);
                    await CopyFileAsync(RollbackPath,undo);
                    RemoveIdleSidecars(livePath);
                    File.Move(undo,livePath,true);
                }
                finally { Cleanup(undo); }
            }
            else if(replaced && !hadCurrent) File.Delete(livePath);
            File.Delete(PendingPath);
            if(File.Exists(RollbackPath)) File.Move(RollbackPath,PreviousPath,true);
            throw;
        }
        finally { Cleanup(install); Cleanup(save); }
        if(File.Exists(RollbackPath)) File.Move(RollbackPath,PreviousPath,true);
    }

    private sealed class WalCheckpoint
    {
        public int busy { get; set; }
    }

    private static async Task CopyFileAsync(string from,string to)
    {
        await using var source=File.OpenRead(from);
        await WriteFileAsync(source,to);
    }

    private static async Task WriteFileAsync(Stream source,string path)
    {
        await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
        await source.CopyToAsync(output);
        await output.FlushAsync();
        output.Flush(flushToDisk:true);
    }

    internal static void RemoveIdleSidecars(string path)
    {
        foreach(var suffix in new[]{"-wal","-journal","-shm"})
        {
            var sidecar=new FileInfo(path+suffix);
            if(!sidecar.Exists)continue;
            if(suffix!="-shm" && sidecar.Length!=0)
                throw new IOException("توجد كتابة غير مكتملة في قاعدة البيانات. أوقف التطبيق وأعد المحاولة.");
            sidecar.Delete();
        }
    }

    private static void Cleanup(string path)
    {
        // These paths are unique, never the live or rollback database.
        foreach(var suffix in new[]{"","-wal","-shm","-journal"})
            if(File.Exists(path+suffix)) File.Delete(path+suffix);
    }

    private static readonly Dictionary<string,string[]> Required=new(StringComparer.OrdinalIgnoreCase)
    {
        ["AppUsers"]=["Id","Email","FullName","PasswordHash","PasswordSalt","Role","IsActive","IsDeleted"],
        ["Farms"]=["Id","Name","IsDeleted"],
        ["Customers"]=["Id","Name","OpeningBalance","IsDeleted"],
        ["Creditors"]=["Id","Name","IsDeleted"],
        ["QatTypes"]=["Id","Name"],
        ["SalesInvoices"]=["Id","InvoiceNumber","FarmId","InvoiceDate","GrossAmount","AmountDue","AmountPaid","ZakatAmount","ZakatStatus","Status","IsDeleted"],
        ["SalesInvoiceItems"]=["Id","InvoiceId","QatTypeId","Quantity","UnitPrice","TotalPrice","IsDeleted"],
        ["InvoiceExpenses"]=["Id","InvoiceId","ExpenseTypeId","Amount","IsDeleted"],
        ["CultivationExpenses"]=["Id","FarmId","Amount","PaidAmount","DebtStatus","IsDeleted"],
        ["CustomerPayments"]=["Id","CustomerId","SalesInvoiceId","Amount","PaymentDate","IsDeleted"],
        ["CultivationDebtPayments"]=["Id","CultivationExpenseId","CreditorId","Amount","PaymentDate","IsDeleted"],
    };

    internal static async Task ValidateAsync(string path)
    {
        // Check before opening SQLite; do not accidentally accept text, a
        // browser export, or an empty file SQLite could interpret as a new DB.
        byte[] magic=new byte[16];
        await using(var source=File.OpenRead(path))
        {
            if(source.Length<512 || await source.ReadAtLeastAsync(magic,magic.Length,false)!=magic.Length ||
                !magic.AsSpan().SequenceEqual("SQLite format 3\0"u8))
                throw new InvalidDataException("اختر نسخة قاعدة بيانات عواد سوفت بصيغة SQLite (.db3).");
        }

        var db=new SQLiteAsyncConnection(path,SQLiteOpenFlags.ReadOnly);
        try
        {
            if(!string.Equals(await db.ExecuteScalarAsync<string>("PRAGMA integrity_check"),"ok",StringComparison.Ordinal))
                throw new InvalidDataException("ملف النسخة الاحتياطية تالف.");
            foreach(var (table,expected) in Required)
            {
                if(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=? COLLATE NOCASE",table)!=1)
                    throw new InvalidDataException("الملف لا يحتوي جدولًا مطلوبًا من قاعدة عواد سوفت: "+table);
                var cols=await db.GetTableInfoAsync(table);
                var actual=cols.Select(c=>c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if(expected.Any(col=>!actual.Contains(col)))
                    throw new InvalidDataException("بنية جدول غير متوافقة مع نسخة عواد سوفت: "+table);
            }
            if(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AppUsers WHERE Role=0 AND IsActive=1 AND IsDeleted=0 AND length(Email)>0 AND length(PasswordHash)>0 AND length(PasswordSalt)>0")==0)
                throw new InvalidDataException("النسخة لا تحتوي حساب مدير نشطًا صالحًا.");
        }
        catch(SQLiteException ex){ throw new InvalidDataException("تعذرت قراءة نسخة عواد سوفت.",ex); }
        finally { await db.CloseAsync(); }
    }
}
