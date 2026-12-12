using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;

namespace QatFarm.Mobile.Services;

public sealed class BackupService
{
    private readonly MobileDb _db;
    public string LastRestoreWarning => _db.RestoreWarning;
    public BackupService(MobileDb db) => _db=db;
    public Task<string> CreateBackupAsync()=>_db.CreateBackupSnapshotAsync();
    public async Task ShareBackupAsync()
    {
        var path=await CreateBackupAsync();
        await Share.Default.RequestAsync(new ShareFileRequest{Title="نسخة احتياطية لعواد سوفت",File=new ShareFile(path)});
    }
    public async Task<bool> RestoreBackupAsync()
    {
        var result=await FilePicker.Default.PickAsync(new PickOptions{PickerTitle="اختر ملف النسخة الاحتياطية"});
        if(result is null)return false;
        await using var stream=await result.OpenReadAsync();
        await _db.ReplaceDatabaseAsync(stream);
        return true;
    }
}
