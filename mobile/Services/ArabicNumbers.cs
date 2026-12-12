using System.Globalization;
namespace QatFarm.Mobile.Services;

public static class ArabicNumbers
{
    private static readonly string[] Units = ["","واحد","اثنان","ثلاثة","أربعة","خمسة","ستة","سبعة","ثمانية","تسعة"];
    private static readonly string[] Teens = ["عشرة","أحد عشر","اثنا عشر","ثلاثة عشر","أربعة عشر","خمسة عشر","ستة عشر","سبعة عشر","ثمانية عشر","تسعة عشر"];
    private static readonly string[] Tens = ["","","عشرون","ثلاثون","أربعون","خمسون","ستون","سبعون","ثمانون","تسعون"];
    private static readonly string[] Hundreds = ["","مائة","مائتان","ثلاثمائة","أربعمائة","خمسمائة","ستمائة","سبعمائة","ثمانمائة","تسعمائة"];
    private static readonly string[] Singular = ["","ألف","مليون","مليار","تريليون","كوادريليون","كوينتليون","سكستليون","سبتيليون","أوكتيليون"];
    private static readonly string[] Dual = ["","ألفان","مليونان","ملياران","تريليونان","كوادريليونان","كوينتليونان","سكستليونان","سبتيليونان","أوكتيليونان"];
    private static readonly string[] Plural = ["","آلاف","ملايين","مليارات","تريليونات","كوادريليونات","كوينتليونات","سكستليونات","سبتيليونات","أوكتيليونات"];
    private static string Group(int n)
    {
        var parts = new List<string>();
        if (n >= 100) parts.Add(Hundreds[n/100]);
        n %= 100;
        if (n >= 10 && n < 20) parts.Add(Teens[n-10]);
        else
        {
            if (n%10 != 0) parts.Add(Units[n%10]);
            if (n>=20) parts.Add(Tens[n/10]);
        }
        return string.Join(" و",parts);
    }
    private static string Integer(decimal n)
    {
        if(n==0) return "صفر";
        var groups=new List<string>();
        for(int scale=0;n>0;scale++)
        {
            int g=(int)(n%1000m);
            n=decimal.Truncate(n/1000m);
            if(g==0) continue;
            string part=scale==0?Group(g):g==1?Singular[scale]:g==2?Dual[scale]:
                (g==200?"مائتا":Group(g))+" "+(g>=3 && g<=10?Plural[scale]:Singular[scale]);
            groups.Insert(0,part);
        }
        return string.Join(" و",groups);
    }
    public static string Words(decimal value)
    {
        value=decimal.Round(value,2,MidpointRounding.AwayFromZero);
        string sign=value<0?"سالب ":"";
        value=Math.Abs(value);
        decimal whole=decimal.Truncate(value);
        int fraction=(int)((value-whole)*100m);
        return sign+Integer(whole)+(fraction==0?"":" و"+Integer(fraction)+" من مائة");
    }
    public static string MoneyWords(decimal value) => Words(value)+" (ريال يمني)";
    // Use the same rounding rule for digits and words, including a half-cent.
    // Formatting the unrounded decimal uses a different midpoint rule in .NET.
    private static decimal DisplayValue(decimal value) => decimal.Round(value,2,MidpointRounding.AwayFromZero);
    public static string Money(decimal value) => DisplayValue(value).ToString("N2",CultureInfo.InvariantCulture)+" — "+MoneyWords(value);
    public static string Count(decimal value) => DisplayValue(value).ToString("0.##",CultureInfo.InvariantCulture)+" — "+Words(value);
    public static string Percent(decimal value) => DisplayValue(value).ToString("0.##",CultureInfo.InvariantCulture)+"% — "+Words(value)+" بالمائة";
    public static decimal ZakatBase(decimal gross,decimal expenses,bool afterExpenses) =>
        Math.Max(0m,afterExpenses?gross-expenses:gross);
    public static decimal Zakat(decimal gross,decimal expenses,decimal percent,bool afterExpenses) =>
        Math.Round(ZakatBase(gross,expenses,afterExpenses)*percent/100m,2);

    // HTML number inputs reject Arabic keyboard digits on some Android WebViews.
    // Parse explicitly, without silently treating invalid input as zero.
    public static bool TryInput(string? raw, out decimal value, bool whole=false)
    {
        value=0;
        if(string.IsNullOrWhiteSpace(raw) || raw.Length>128) return false;
        var s=new System.Text.StringBuilder();
        foreach(char c in raw.Trim())
        {
            if(c>='٠' && c<='٩') s.Append((char)('0'+c-'٠'));
            else if(c>='۰' && c<='۹') s.Append((char)('0'+c-'۰'));
            else if(c=='٫') s.Append('.');
            else if(c=='٬') s.Append(',');
            else s.Append(c);
        }
        string normalized=s.ToString();
        // Commas must be genuine thousands separators, never a decimal guess.
        if(!System.Text.RegularExpressions.Regex.IsMatch(normalized,@"^(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(?:\.[0-9]{0,2})?$")) return false;
        if(!decimal.TryParse(normalized.Replace(",",""),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var parsed)) return false;
        if(whole ? parsed>int.MaxValue || normalized.Contains('.') : parsed>1000000000000m) return false;
        value=parsed;
        return true;
    }
    public static string BasisLabel(bool afterExpenses) => afterExpenses?"بعد خصم مصروفات الفاتورة":"قبل خصم المصروفات (إجمالي البيع)";
}
