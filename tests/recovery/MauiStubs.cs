namespace Microsoft.Maui.Storage;
public static class FileSystem
{
    public static string AppDataDirectory { get; set; } = "";
    public static string CacheDirectory { get; set; } = "";
}
public sealed class Preferences
{
    public static Preferences Default { get; }=new();
    private readonly Dictionary<string,bool> _settings=new();
    public bool Get(string key,bool fallback)=>_settings.GetValueOrDefault(key,fallback);
    public void Set(string key,bool value)=>_settings[key]=value;
}
