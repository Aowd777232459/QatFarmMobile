using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

var file = Path.Combine(Path.GetTempPath(), $"awad-access-{Guid.NewGuid():N}.db3");
var conn = new SQLiteAsyncConnection(file, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex);
static void Check(bool result, string message)
{
    if(!result) throw new Exception(message);
}
static async Task Reject(Func<Task> action, string message)
{
    try { await action(); }
    catch(InvalidOperationException) { return; }
    throw new Exception(message);
}
try
{
    await conn.CreateTablesAsync(CreateFlags.None, typeof(AppUser), typeof(Farm), typeof(SalesInvoice));
    var session = new AppSession(new MobileDb(conn));
    const string freshPassword = "AwadFixture123456";
    const string rotatedPassword = "PasswordFixture9876";
    const string legacyPassword = "Qat@2026#ChangeMe";
    Check(await session.NeedsInitialOwnerAsync(), "fresh install should ask for owner setup");
    await Reject(() => session.CreateInitialOwnerAsync("Test Owner", "test@example.com", legacyPassword), "legacy password must not be reseeded");
    await session.CreateInitialOwnerAsync("Test Owner", "test@example.com", freshPassword);
    Check(session.IsAdmin && session.CanRecordPayments && !await session.NeedsInitialOwnerAsync(), "create exactly one initial owner");
    await Reject(() => session.CreateInitialOwnerAsync("Second Owner", "new@example.com", freshPassword), "reject a second owner bootstrap");
    session.Logout();
    Check(!(await session.LoginAsync("test@example.com", "wrong")).Success, "reject bad password");
    Check((await session.LoginAsync("TEST@example.com", freshPassword)).Success, "existing non-default password still works");
    session.Logout();
    var (hash, salt) = PasswordHasher.HashPassword(legacyPassword);
    await conn.InsertAsync(new AppUser
    {
        Email = "legacy@example.com", FullName = "Legacy Admin", PasswordHash = hash, PasswordSalt = salt,
        Role = UserRole.Administrator, IsActive = true
    });
    Check(!(await session.LoginAsync("legacy@example.com", legacyPassword)).Success &&
        session.MustReplaceLegacyPassword && !session.IsAuthenticated, "legacy default can only reach compulsory migration");
    await Reject(() => session.ReplaceLegacyPasswordAsync(legacyPassword), "legacy -> legacy must fail");
    await session.ReplaceLegacyPasswordAsync(rotatedPassword);
    Check(session.IsAdmin && !session.MustReplaceLegacyPassword, "rotate the legacy password before granting access");
    session.Logout();
    Check(!(await session.LoginAsync("legacy@example.com", legacyPassword)).Success, "retired credential must fail");
    Check((await session.LoginAsync("legacy@example.com", rotatedPassword)).Success, "rotated credential must survive a new login");
    await conn.DeleteAllAsync<AppUser>();
    await conn.InsertAsync(new Farm { Name = "Existing records" });
    session.Logout();
    await Reject(() => session.NeedsInitialOwnerAsync(), "no bootstrap over occupied database with missing users");
    Console.WriteLine("PASS: fresh owner, existing login, default rotation, occupied ledger guard.");
}
finally { await conn.CloseAsync(); File.Delete(file); }
