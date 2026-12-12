using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

public sealed class AppSession
{
    private readonly MobileDb _db;
    public AppSession(MobileDb db) => _db = db;

    public AppUser? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser is not null;
    public bool IsAdmin => CurrentUser?.Role == UserRole.Administrator;
    public bool CanRecordPayments => CurrentUser?.Role is UserRole.Administrator or UserRole.Accountant;
    public event Action? Changed;

    public async Task<(bool Success, string Message)> LoginAsync(string email, string password)
    {
        var db = await _db.GetAsync();
        var normalized = email.Trim().ToLowerInvariant();
        var user = await db.Table<AppUser>()
            .Where(x => x.Email == normalized && !x.IsDeleted)
            .FirstOrDefaultAsync();
        if (user is null || !user.IsActive) return (false, "الحساب غير موجود أو موقوف.");
        if (!PasswordHasher.Verify(password, user.PasswordHash, user.PasswordSalt))
            return (false, "كلمة المرور غير صحيحة.");
        user.LastLoginAt = DateTime.Now;
        await db.UpdateAsync(user);
        CurrentUser = user;
        Changed?.Invoke();
        return (true, string.Empty);
    }

    public async Task<bool> IsNewAsync()=>(await (await _db.GetAsync()).Table<AppUser>().CountAsync())==0;

    public async Task RegisterOwnerAsync(string name,string email,string password)
    {
        if(string.IsNullOrWhiteSpace(name)||string.IsNullOrWhiteSpace(email)||password.Trim().Length<8)
            throw new InvalidOperationException("أدخل الاسم والبريد وكلمة مرور من ثمانية محارف على الأقل.");
        var db=await _db.GetAsync();
        await db.RunInTransactionAsync(c=>{
            if(c.Table<AppUser>().Count()!=0) throw new InvalidOperationException("حساب المدير موجود مسبقاً.");
            var (hash,salt)=PasswordHasher.HashPassword(password);
            c.Insert(new AppUser{Email=email.Trim().ToLowerInvariant(),FullName=name.Trim(),Role=UserRole.Administrator,
                PasswordHash=hash,PasswordSalt=salt,IsActive=true});
        });
    }

    public void Logout() { CurrentUser = null; Changed?.Invoke(); }
}
