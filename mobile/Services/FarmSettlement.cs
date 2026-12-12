using QatFarm.Mobile.Models;
using SQLite;

namespace QatFarm.Mobile.Services;

[Table("FarmSettlementPolicies")]
public sealed class FarmSettlementPolicy
{
    [PrimaryKey] public long FarmId { get; set; }
    public decimal OwnerPercent { get; set; }
    public decimal ShareOfPartnerPercent { get; set; }
    public DateTime StartDate { get; set; }
    public decimal OpeningLoss { get; set; }
}

public sealed record SettlementLine(SalesInvoice Invoice, decimal Opening, decimal Recovery,
    decimal Closing, decimal Distributable, decimal PrivateRight, decimal HalfRight, decimal PartnerRight)
{
    // Loss arising on this invoice, separate from cultivation costs already included in Opening.
    public decimal AddedLoss => FarmSettlement.Money(Closing-Opening+Recovery);
}

public static class FarmSettlement
{
    public static decimal Money(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    // Accept Arabic-Indic, Eastern Arabic-Indic and ASCII digits independently of device locale.
    // A decimal separator is a dot or Arabic decimal mark; grouping must be unambiguous.
    public static bool TryReadAmount(string? input, out decimal amount)
    {
        amount=0;
        if(string.IsNullOrWhiteSpace(input))return false;
        var normalized=new System.Text.StringBuilder();
        foreach(var c in input.Trim())
        {
            if(c>='٠'&&c<='٩')normalized.Append((char)('0'+c-'٠'));
            else if(c>='۰'&&c<='۹')normalized.Append((char)('0'+c-'۰'));
            else if(c=='٫')normalized.Append('.');
            else if(c=='٬')normalized.Append(',');
            else normalized.Append(c);
        }
        var s=normalized.ToString();
        if(!System.Text.RegularExpressions.Regex.IsMatch(s,@"^(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(?:\.[0-9]{1,2})?$"))return false;
        return decimal.TryParse(s,System.Globalization.NumberStyles.AllowDecimalPoint|System.Globalization.NumberStyles.AllowThousands,
            System.Globalization.CultureInfo.InvariantCulture,out amount) && amount<=long.MaxValue/100m;
    }
    public static decimal ReadAmountOrInvalid(string? input)=>TryReadAmount(input,out var amount)?amount:-1m;

    // Expenses before StartDate belong to the explicitly reconciled opening balance.
    // Same-day cultivation costs are recognized before sales. Drafts and cancellations never earn rights.
    public static List<SettlementLine> Calculate(IEnumerable<SalesInvoice> invoices,
        IEnumerable<CultivationExpense> costs, FarmSettlementPolicy policy)
    {
        if(policy.OwnerPercent < 0 || policy.OwnerPercent > 100 ||
            policy.ShareOfPartnerPercent < 0 || policy.ShareOfPartnerPercent > 100 || policy.OpeningLoss < 0)
            throw new ArgumentException("إعدادات التصفية غير صالحة.");
        var pending = new Queue<CultivationExpense>(costs.Where(c=>!c.IsDeleted && c.FarmId==policy.FarmId &&
            c.ExpenseDate.Date>=policy.StartDate.Date).OrderBy(c=>c.ExpenseDate.Date).ThenBy(c=>c.Id));
        var balance=Money(policy.OpeningLoss);
        var result=new List<SettlementLine>();
        foreach(var i in invoices.Where(i=>!i.IsDeleted && i.Status==InvoiceStatus.Posted &&
            i.FarmId==policy.FarmId && i.InvoiceDate.Date>=policy.StartDate.Date)
            .OrderBy(i=>i.InvoiceDate.Date).ThenBy(i=>i.Id))
        {
            while(pending.Count>0 && pending.Peek().ExpenseDate.Date<=i.InvoiceDate.Date)
                balance=Money(balance+Math.Max(0,pending.Dequeue().Amount));
            var opening=balance;
            var current=Money(i.GrossAmount-i.TotalExpenses-i.ZakatAmount);
            var recovery=Math.Min(balance,Math.Max(0,current));
            balance=Money(balance-recovery+Math.Max(0,-current));
            var distributable=Money(Math.Max(0,current-recovery));
            var own=Money(distributable*policy.OwnerPercent/100);
            var share=Money((distributable-own)*policy.ShareOfPartnerPercent/100);
            result.Add(new(i,opening,recovery,balance,distributable,own,share,distributable-own-share));
        }
        return result;
    }

    public static string Words(decimal value)
    {
        var negative=value<0;
        value=Math.Abs(Money(value));
        if(value>=1000000000000000m) return value.ToString("N2");
        var whole=(long)value;
        var fraction=(int)((value-whole)*100);
        return (negative?"سالب ":"")+IntegerWords(whole)+" ريال يمني"+
            (fraction==0?"":" و"+IntegerWords(fraction)+" جزء من مائة ريال");
    }
    public static string IntegerWords(long n)
    {
        if(n==0)return "صفر";
        if(n<0)return "سالب "+IntegerWords(-n);
        string[] one=["","واحد","اثنان","ثلاثة","أربعة","خمسة","ستة","سبعة","ثمانية","تسعة","عشرة","أحد عشر","اثنا عشر","ثلاثة عشر","أربعة عشر","خمسة عشر","ستة عشر","سبعة عشر","ثمانية عشر","تسعة عشر"];
        string[] tens=["","","عشرون","ثلاثون","أربعون","خمسون","ستون","سبعون","ثمانون","تسعون"];
        string[] hundreds=["","مائة","مائتان","ثلاثمائة","أربعمائة","خمسمائة","ستمائة","سبعمائة","ثمانمائة","تسعمائة"];
        if(n<20)return one[(int)n];
        if(n<100)return n%10==0?tens[(int)(n/10)]:one[(int)(n%10)]+" و"+tens[(int)(n/10)];
        if(n<1000)return hundreds[(int)(n/100)]+(n%100==0?"":" و"+IntegerWords(n%100));
        (long size,string single,string dual,string plural)[] units=[
            (1000000000000L,"تريليون","تريليونان","تريليونات"),
            (1000000000L,"مليار","ملياران","مليارات"),(1000000L,"مليون","مليونان","ملايين"),(1000L,"ألف","ألفان","آلاف")];
        foreach(var u in units)if(n>=u.size){
            var q=n/u.size;var rest=n%u.size;
            var part=q==1?u.single:q==2?u.dual:IntegerWords(q)+" "+(q>=3&&q<=10?u.plural:u.single);
            return part+(rest==0?"":" و"+IntegerWords(rest));
        }
        return n.ToString();
    }
}
