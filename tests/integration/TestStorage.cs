// Supply only the MAUI storage locations and the public sharing opt-in.
// The app's SQLite engine, schema, journal, archive triggers and services run unchanged.
namespace Microsoft.Maui.Storage;
public static class FileSystem
{
    public static string AppDataDirectory {get;set;}=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
    public static string CacheDirectory=>AppDataDirectory;
}
public class Preferences
{
    public static Preferences Default {get;}=new();
    public bool Get(string key,bool fallback)=>fallback;
    public void Set(string key,bool value){}
}
