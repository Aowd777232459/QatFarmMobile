using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Maui.Storage;
using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

public sealed class NetworkSale
{
    public string Number {get;set;}="";
    public string Origin {get;set;}="";
    public string Farm {get;set;}="";
    public string Date {get;set;}="";
    public string Status {get;set;}="";
    public decimal Gross {get;set;}
    public decimal Expenses {get;set;}
    public decimal Zakat {get;set;}
    public decimal Net {get;set;}
    public decimal Paid {get;set;}
    public decimal Due {get;set;}
    public long Revision {get;set;}
}

public static class SalesNetwork
{
    private static readonly HttpClient Client = new(new HttpClientHandler {AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(12)};
    private static readonly SemaphoreSlim Gate = new(1,1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web){NumberHandling=JsonNumberHandling.AllowReadingFromString};
    private const string ConfigKey="qatfarm_sales_network_v1", OriginKey="qatfarm_sales_origin_v1";
    private sealed record Config(string Url,string Token,bool Publish);
    private static Uri Endpoint(string url)
    {
        if(!Uri.TryCreate(url.Trim(),UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps ||
           !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
           uri.AbsolutePath!="/")
            throw new InvalidOperationException("أدخل عنوان خادم HTTPS فقط، دون مسار إضافي.");
        return new Uri(uri,"/v1/sales");
    }
    private static async Task<Config?> GetConfig()
    {
        var raw=await SecureStorage.Default.GetAsync(ConfigKey);
        return raw is null?null:JsonSerializer.Deserialize<Config>(raw,Json);
    }
    public static async Task<bool> ConfiguredAsync()=>await GetConfig()!=null;
    public static async Task ConfigureAsync(string url,string token,bool publish)
    {
        Endpoint(url);
        if(token.Trim().Length<32 || token.Any(char.IsWhiteSpace))throw new InvalidOperationException("أدخل مفتاح وصول صحيحًا.");
        await SecureStorage.Default.SetAsync(ConfigKey,JsonSerializer.Serialize(new Config(url.Trim(),token.Trim(),publish),Json));
    }
    public static void Disconnect()=>SecureStorage.Default.Remove(ConfigKey);
    private static async Task<string> Origin()
    {
        var value=await SecureStorage.Default.GetAsync(OriginKey);
        if(!string.IsNullOrEmpty(value))return value;
        value=Guid.NewGuid().ToString("N");
        await SecureStorage.Default.SetAsync(OriginKey,value);
        return value;
    }
    private static HttpRequestMessage Request(HttpMethod method,Config c)
    {
        var request=new HttpRequestMessage(method,Endpoint(c.Url));
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",c.Token);
        return request;
    }
    public static async Task<List<NetworkSale>> ReadAsync()
    {
        var c=await GetConfig()??throw new InvalidOperationException("اضبط الاتصال بالخادم أولًا.");
        using var request=Request(HttpMethod.Get,c);
        using var response=await Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<NetworkSale>>(Json)??[];
    }
    // Local save remains authoritative; failed publication must never roll it back.
    public static async Task<string> PublishAsync(QatFarmService service,long id)
    {
        await Gate.WaitAsync();
        try
        {
            var c=await GetConfig();
            if(c is null || !c.Publish)return "local";
            var d=await service.GetInvoiceDetailsAsync(id);
            var i=d.Invoice;
            var row=new NetworkSale{Number=i.InvoiceNumber,Origin=await Origin(),Farm=d.Farm.Name,
                Date=i.InvoiceDate.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),Status=i.Status.ToString(),
                Gross=i.GrossAmount,Expenses=i.TotalExpenses,Zakat=i.ZakatAmount,Net=i.NetAmount,Paid=i.AmountPaid,Due=i.AmountDue};
            using var request=Request(HttpMethod.Put,c);
            request.Content=JsonContent.Create(row,options:Json);
            using var response=await Client.SendAsync(request);
            if(response.StatusCode==HttpStatusCode.Conflict)return "conflict";
            return response.IsSuccessStatusCode?"ok":"failed";
        }
        catch(Exception){return "failed";}
        finally{Gate.Release();}
    }
}
