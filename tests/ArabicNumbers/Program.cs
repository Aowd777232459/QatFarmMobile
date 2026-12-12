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

// Printed digits and the written amount must agree at the rounding boundary.
Equal(ArabicNumbers.Money(1.005m),"1.01 — واحد وواحد من مائة (ريال يمني)");
Equal(ArabicNumbers.Money(-1.005m),"-1.01 — سالب واحد وواحد من مائة (ريال يمني)");
Equal(ArabicNumbers.Count(2.005m),"2.01 — اثنان وواحد من مائة");
Equal(ArabicNumbers.Percent(2.005m),"2.01% — اثنان وواحد من مائة بالمائة");
Equal(ArabicNumbers.Words(1000000000000000m),"كوادريليون");
Equal(ArabicNumbers.Words(200000),"مائتا ألف");
Equal(ArabicNumbers.Words(200000000),"مائتا مليون");
foreach(var number in new[]{decimal.MaxValue,decimal.MinValue,(decimal)long.MinValue,long.MaxValue/100m})
{
    var words=ArabicNumbers.Words(number);
    Equal(words.Any(char.IsDigit),false);
    Equal(words.StartsWith("سالب "),number<0);
}
foreach(var input in new[]{"1000000000001","2147483648.00",new string('1',129)})
{
    Equal(ArabicNumbers.TryInput(input,out var invalid,true),false);
    Equal(invalid,0m);
}
var priorCulture=System.Globalization.CultureInfo.CurrentCulture;
try
{
    System.Globalization.CultureInfo.CurrentCulture=new System.Globalization.CultureInfo("fr-FR");
    Equal(ArabicNumbers.Money(1234.5m).StartsWith("1,234.50 — "),true);
}
finally {System.Globalization.CultureInfo.CurrentCulture=priorCulture;}

// Wrapping keeps whole grapheme clusters, blank paragraphs and long references.
float Measure(string text)=>System.Globalization.StringInfo.ParseCombiningCharacters(text).Length;
var longArabic=string.Concat(Enumerable.Repeat("مُ",800));
var wrapped=PdfLines.Wrap(longArabic,Measure,40).ToArray();
Equal(string.Concat(wrapped),longArabic);
Equal(wrapped.All(x=>Measure(x)<=40),true);
Equal(string.Join("|",PdfLines.Wrap("الأول\n\nالثاني",Measure,40)),"الأول||الثاني");
Equal(PdfLines.Fit("مُحَاسَبَة",Measure,3),"مُحَ…");
Equal(PdfLines.Fit("نص",Measure,0),"");
Equal(PdfLines.Fit("نص",Measure,1),"…");
Console.WriteLine("Extreme amounts, consistent rounding and Unicode PDF wrapping passed.");

// Weekly/monthly reminders retain their original due date after a late boot.
var due=new DateTime(2026,12,1,9,0,0);
Equal(ZakatSchedule.First(new DateTime(2026,12,12,22,0,0),7),new DateTime(2026,12,19,9,0,0));
Equal(ZakatSchedule.Following(due,new DateTime(2026,12,4,10,0,0),7),new DateTime(2026,12,8,9,0,0));
Equal(ZakatSchedule.Following(due,new DateTime(2026,12,8,8,0,0),7),new DateTime(2026,12,8,9,0,0));
Equal(ZakatSchedule.Following(due,new DateTime(2026,12,8,9,0,0),7),new DateTime(2026,12,15,9,0,0));
Equal(ZakatSchedule.Following(due,new DateTime(2027,1,2,10,0,0),30),new DateTime(2027,1,30,9,0,0));
Equal(ZakatSchedule.Following(due,due.AddMinutes(-1),1),due);
foreach(var days in new[]{0,-1,2,31})Equal(ZakatSchedule.IsInterval(days),false);
Console.WriteLine("Daily, weekly and 30-day reminder cadence passed.");
