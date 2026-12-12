using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

public sealed class AppSession
{
    private readonly MobileDb _db;
    public AppSession(MobileDb db)
    {
        _db=db;
        _db.Replaced+=Logout;
    }

    public AppUser? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser is not null;
    public bool IsAdmin => CurrentUser?.Role == UserRole.Administrator;
    public bool CanRecordPayments => CurrentUser?.Role is UserRole.Administrator or UserRole.Accountant;
    public event Action? Changed;

    internal void RequireAdministrator(SQLite.SQLiteConnection db)
    {
        var current=CurrentUser;
        var stored=current is null?null:db.Find<AppUser>(current.Id);
        if(stored is null || stored.IsDeleted || !stored.IsActive || stored.Role!=UserRole.Administrator ||
           current!.Role!=stored.Role || current.Email!=stored.Email ||
           current.PasswordHash!=stored.PasswordHash || current.PasswordSalt!=stored.PasswordSalt)
            throw new UnauthorizedAccessException("انتهت صلاحية جلسة المدير. سجّل الدخول مجددًا قبل المزامنة.");
    }

    public async Task<(bool Success, string Message)> LoginAsync(string email, string password)
    {
        var normalized = email.Trim().ToLowerInvariant();
        (bool Success,string Message) result=(false,"الحساب غير موجود أو موقوف.");
        try
        {
            await _db.WriteAsync(db=>
            {
                var user=db.Table<AppUser>().Where(x=>x.Email==normalized&&!x.IsDeleted).FirstOrDefault();
                if(user is null||!user.IsActive)return;
                if(!PasswordHasher.Verify(password,user.PasswordHash,user.PasswordSalt))
                {
                    result=(false,"كلمة المرور غير صحيحة.");
                    return;
                }
                user.LastLoginAt=DateTime.Now;
                db.Update(user);
                CurrentUser=user;
                result=(true,string.Empty);
            });
        }
        catch{Logout();throw;}
        if(!result.Success)CurrentUser=null;
        Changed?.Invoke();
        return result;
    }

    public async Task<bool> IsNewAsync()=>(await (await _db.GetAsync()).Table<AppUser>().CountAsync())==0;

    public async Task RegisterOwnerAsync(string name,string email,string password)
    {
        if(string.IsNullOrWhiteSpace(name)||string.IsNullOrWhiteSpace(email)||password.Trim().Length<8)
            throw new InvalidOperationException("أدخل الاسم والبريد وكلمة مرور من ثمانية محارف على الأقل.");
        await _db.WriteAsync(c=>{
            if(c.Table<AppUser>().Count()!=0) throw new InvalidOperationException("حساب المدير موجود مسبقاً.");
            var (hash,salt)=PasswordHasher.HashPassword(password);
            c.Insert(new AppUser{Email=email.Trim().ToLowerInvariant(),FullName=name.Trim(),Role=UserRole.Administrator,
                PasswordHash=hash,PasswordSalt=salt,IsActive=true});
        });
    }

    public void Logout() { CurrentUser = null; Changed?.Invoke(); }
}
