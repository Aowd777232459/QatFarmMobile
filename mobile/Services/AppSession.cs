using System.Net.Mail;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

public sealed class AppSession
{
    // Migration marker for already-issued older databases, never seeded or autofilled.
    private const string LegacyPassword = "Qat@2026#ChangeMe";
    private readonly MobileDb _db;
    private long? pendingPasswordChange;
    public AppSession(MobileDb db) => _db = db;

    public AppUser? CurrentUser { get; private set; }
    public bool IsAuthenticated => CurrentUser is not null;
    public bool IsAdmin => CurrentUser?.Role == UserRole.Administrator;
    public bool CanRecordPayments => CurrentUser?.Role is UserRole.Administrator or UserRole.Accountant;
    public bool MustReplaceLegacyPassword => pendingPasswordChange.HasValue;
    public event Action? Changed;

    public async Task<bool> NeedsInitialOwnerAsync()
    {
        var db = await _db.GetAsync();
        if (await db.Table<AppUser>().CountAsync() != 0) return false;
        if (await db.Table<Farm>().CountAsync() != 0 || await db.Table<SalesInvoice>().CountAsync() != 0)
            throw new InvalidOperationException("تحتوي قاعدة البيانات على سجلات بلا حساب مدير. استعد نسخة سليمة.");
        return true;
    }

    public async Task<(bool Success, string Message)> LoginAsync(string email, string password)
    {
        pendingPasswordChange = null;
        var db = await _db.GetAsync();
        var normalized = email.Trim().ToLowerInvariant();
        var user = await db.Table<AppUser>()
            .Where(x => x.Email == normalized && !x.IsDeleted)
            .FirstOrDefaultAsync();
        if (user is null || !user.IsActive) return (false, "الحساب غير موجود أو موقوف.");
        if (!PasswordHasher.Verify(password, user.PasswordHash, user.PasswordSalt))
            return (false, "كلمة المرور غير صحيحة.");
        if (user.Role == UserRole.Administrator && password == LegacyPassword)
        {
            pendingPasswordChange = user.Id;
            return (false, "يجب تغيير كلمة المرور الافتراضية قبل فتح السجلات.");
        }
        user.LastLoginAt = DateTime.Now;
        await db.UpdateAsync(user);
        CurrentUser = user;
        Changed?.Invoke();
        return (true, string.Empty);
    }

    public async Task CreateInitialOwnerAsync(string name, string email, string password)
    {
        name = name.Trim();
        email = email.Trim().ToLowerInvariant();
        ValidatePassword(password);
        if (name.Length is < 2 or > 100) throw new InvalidOperationException("أدخل اسمًا بين حرفين ومائة حرف.");
        if (email.Length > 140 || !MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
            throw new InvalidOperationException("أدخل بريدًا إلكترونيًا صحيحًا.");
        var (hash, salt) = PasswordHasher.HashPassword(password);
        var db = await _db.GetAsync();
        AppUser? owner = null;
        await db.RunInTransactionAsync(tx =>
        {
            if (tx.Table<AppUser>().Count() != 0)
                throw new InvalidOperationException("تم إنشاء حساب المدير مسبقًا. سجّل الدخول.");
            if (tx.Table<Farm>().Count() != 0 || tx.Table<SalesInvoice>().Count() != 0)
                throw new InvalidOperationException("لا يمكن إنشاء حساب جديد فوق سجلات موجودة بلا مدير.");
            owner = new AppUser
            {
                FullName = name, Email = email, PasswordHash = hash, PasswordSalt = salt,
                Role = UserRole.Administrator, IsActive = true, LastLoginAt = DateTime.Now
            };
            tx.Insert(owner);
        });
        CurrentUser = owner;
        Changed?.Invoke();
    }

    public async Task ReplaceLegacyPasswordAsync(string password)
    {
        ValidatePassword(password);
        var id = pendingPasswordChange ?? throw new InvalidOperationException("سجّل الدخول مجددًا.");
        var (hash, salt) = PasswordHasher.HashPassword(password);
        var db = await _db.GetAsync();
        AppUser? user = null;
        await db.RunInTransactionAsync(tx =>
        {
            user = tx.Find<AppUser>(id);
            if (user is null || user.IsDeleted || !user.IsActive || user.Role != UserRole.Administrator ||
                !PasswordHasher.Verify(LegacyPassword, user.PasswordHash, user.PasswordSalt))
                throw new InvalidOperationException("تغيّرت بيانات الحساب. سجّل الدخول مجددًا.");
            user.PasswordHash = hash;
            user.PasswordSalt = salt;
            user.UpdatedAt = DateTime.Now;
            user.LastLoginAt = DateTime.Now;
            tx.Update(user);
        });
        pendingPasswordChange = null;
        CurrentUser = user;
        Changed?.Invoke();
    }

    private static void ValidatePassword(string password)
    {
        if (password.Length is < 12 or > 128 || !password.Any(char.IsLetter) || !password.Any(char.IsDigit) ||
            password == LegacyPassword)
            throw new InvalidOperationException("اختر كلمة مرور جديدة، من ١٢ حرفًا على الأقل وتحتوي أحرفًا وأرقامًا.");
    }

    public void Logout() { pendingPasswordChange = null; CurrentUser = null; Changed?.Invoke(); }
}
