using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;

namespace QatFarm.Mobile.Services;

public sealed record RecoveryBackup(string Path,string Reason,DateTime SavedAt);

public sealed class BackupService
{
    private readonly MobileDb _db;
    public BackupService(MobileDb db) => _db=db;
    public Task<string> CreateBackupAsync()=>_db.CreateBackupSnapshotAsync();
    public async Task<(int Added,DateTime Latest)?> ImportArchiveAsync(AppSession session)
    {
        if(!session.IsAdmin)throw new UnauthorizedAccessException();
        var picked=(await FilePicker.Default.PickMultipleAsync(new PickOptions
            {PickerTitle="اختر ملفات HTML من مجلد العمليات القديم"})).ToArray();
        if(picked.Length==0)return null;
        if(picked.Length>250)throw new InvalidDataException("اختر 250 ملفًا على الأكثر في الدفعة.");
        var documents=new List<string>();
        int remaining=16*1024*1024;
        foreach(var item in picked)
        {
            if(item is null)return null;
            await using var stream=await item.OpenReadAsync();
            using var bytes=new MemoryStream();
            var block=new byte[16384];
            int n;
            while((n=await stream.ReadAsync(block))>0)
            {
                remaining-=n;
                if(remaining<0 || bytes.Length+n>1024*1024)
                    throw new InvalidDataException("الحد ميغابايت واحد للملف و16 ميغابايت للدفعة.");
                bytes.Write(block,0,n);
            }
            documents.Add(new System.Text.UTF8Encoding(false,true).GetString(bytes.ToArray()).TrimStart('\uFEFF'));
        }
        return await LocalArchive.ImportLegacyAsync(_db,session,documents);
    }

    private const string RecordsAsset="awad/records.awad";
    public async Task<RecordTransfer?> GetRecordsAsync(AppSession session,bool bundled)
    {
        if(!session.IsAdmin)throw new UnauthorizedAccessException();
        if(bundled)
        {
            if(!await FileSystem.Current.AppPackageFileExistsAsync(RecordsAsset))return null;
            await using var source=await FileSystem.Current.OpenAppPackageFileAsync(RecordsAsset);
            return await RecordTransfer.ReadAsync(source);
        }
        var item=await FilePicker.Default.PickAsync(new PickOptions{PickerTitle="اختر ملف السجلات بامتداد awad"});
        if(item==null)return null;
        await using var stream=await item.OpenReadAsync();
        return await RecordTransfer.ReadAsync(stream);
    }

    public async Task ShareBackupAsync()
    {
        var path=await CreateBackupAsync();
        await Share.Default.RequestAsync(new ShareFileRequest{Title="نسخة احتياطية لنظام مزارع القات",File=new ShareFile(path)});
    }
    public async Task<bool> RestoreBackupAsync()
    {
        var result=await FilePicker.Default.PickAsync(new PickOptions{PickerTitle="اختر ملف النسخة الاحتياطية"});
        if(result is null)return false;
        await using var stream=await result.OpenReadAsync();
        await _db.ReplaceDatabaseAsync(stream);
        return true;
    }

    // These paths are listed without opening the inaccessible database. The
    // recovery operation itself validates the backup and rejects a healthy DB.
    public IReadOnlyList<RecoveryBackup> RecoverySnapshots()=>_db.Snapshots().Select(path=>new RecoveryBackup(
        path,Path.GetFileName(path).Split('-')[0] switch
        {
            "records"=>"قبل جلب السجلات",
            "sync"=>"قبل المزامنة",
            "restore"=>"قبل الاستعادة",
            "upgrade"=>"قبل التحديث",
            _=>"نسخة تلقائية"
        },File.GetLastWriteTime(path))).ToList();

    public Task<FileResult?> PickRecoveryBackupAsync()=>FilePicker.Default.PickAsync(
        new PickOptions{PickerTitle="اختر النسخة الاحتياطية لاستعادة فتح التطبيق"});

    public async Task RecoverBackupAsync(FileResult file)
    {
        await using var stream=await file.OpenReadAsync();
        await _db.RecoverDatabaseAsync(stream);
    }

    public async Task RecoverSnapshotAsync(string path)
    {
        if(!_db.Snapshots().Contains(path,StringComparer.Ordinal))
            throw new InvalidOperationException("لم تعد النسخة المحددة متاحة. اختر نسخة أخرى.");
        await using var stream=File.OpenRead(path);
        await _db.RecoverDatabaseAsync(stream);
    }
}
