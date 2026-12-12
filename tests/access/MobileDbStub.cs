using SQLite;
namespace QatFarm.Mobile.Data;

// Uses real SQLite while replacing the Android file-location service.
public sealed class MobileDb(SQLiteAsyncConnection conn)
{
    public Task<SQLiteAsyncConnection> GetAsync() => Task.FromResult(conn);
}
