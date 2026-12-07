using QatFarm.Mobile.Services;
static void Equal<T>(T actual,T expected) { if(!Equals(actual,expected)) throw new Exception($"Expected {expected}, got {actual}"); }
Equal(ArabicNumbers.Words(0),"صفر");
Equal(ArabicNumbers.Words(12500),"اثنا عشر ألف وخمسمائة");
Equal(ArabicNumbers.Words(2000),"ألفان");
Equal(ArabicNumbers.Words(3000000),"ثلاثة ملايين");
Equal(ArabicNumbers.Words(-12.50m),"سالب اثنا عشر وخمسون من مائة");
Equal(ArabicNumbers.Words(1.01m),"واحد وواحد من مائة");
Equal(ArabicNumbers.Zakat(100000,20000,5,false),5000m);
Equal(ArabicNumbers.Zakat(100000,20000,5,true),4000m);
Equal(ArabicNumbers.Zakat(100,150,5,true),0m);
Equal(ArabicNumbers.Zakat(100,150,5,false),5m);
Equal(ArabicNumbers.Zakat(100,10,0,true),0m);
Console.WriteLine("Arabic words and both zakat bases passed.");

static decimal Read(string input,bool whole=false)
{
    if(!ArabicNumbers.TryInput(input,out var n,whole))throw new Exception("Rejected: "+input);
    return n;
}
Equal(Read("١٠٠",true),100m);
Equal(Read("١٥٠٠"),1500m);
Equal(Read("۳۰۰",true),300m);
Equal(Read("١٬٥٠٠٫٥٠"),1500.50m);
Equal(Read("1,500.50"),1500.50m);
Equal(Read("٥٠٠٠"),5000m);
Equal(Read("۸۰۰۰"),8000m);
Equal(Read("١٠٠",true)*Read("١٥٠٠")+Read("٣٠٠",true)*Read("١٠٠٠"),450000m);
foreach(var input in new[]{"","abc","1,5","-5","12.345","١٫٢٫٣","1e4"})
    Equal(ArabicNumbers.TryInput(input,out _),false);
Equal(ArabicNumbers.TryInput("1.5",out _,true),false);
Equal(ArabicNumbers.TryInput("2147483648",out _,true),false);
Console.WriteLine("Arabic, Persian and ASCII numeric input and multi-variety sale totals passed.");
