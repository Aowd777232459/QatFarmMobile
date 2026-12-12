using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
var start=new DateTime(2026,1,1);
var p=new FarmSettlementPolicy{FarmId=1,StartDate=start,OpeningLoss=20000,OwnerPercent=50,ShareOfPartnerPercent=50};
SalesInvoice Invoice(long id,decimal gross,decimal exp,decimal zakat,int day=0)=>new(){Id=id,FarmId=1,InvoiceDate=start.AddDays(day),GrossAmount=gross,TotalExpenses=exp,ZakatAmount=zakat,Status=InvoiceStatus.Posted,InvoiceNumber="I"+id};
void Eq(decimal actual,decimal expected,string name){if(actual!=expected)throw new Exception(name+": "+actual+" != "+expected);}
var a=FarmSettlement.Calculate(new[]{Invoice(1,60000,10000,2500)},Array.Empty<CultivationExpense>(),p).Single();
Eq(a.Recovery,20000,"recovery");Eq(a.Closing,0,"closing");Eq(a.Distributable,27500,"distributable");Eq(a.PrivateRight,13750,"private");Eq(a.HalfRight,6875,"half");Eq(a.PartnerRight,6875,"partner");
p.OpeningLoss=70000;
var lines=FarmSettlement.Calculate(new[]{Invoice(1,60000,10000,2500),Invoice(2,30000,0,0,1)},Array.Empty<CultivationExpense>(),p);
Eq(lines[0].Closing,22500,"carry forward");Eq(lines[0].PartnerRight,0,"blocked");Eq(lines[1].Distributable,7500,"residual");Eq(lines[1].PartnerRight,1875,"next partner");
p.OpeningLoss=0;
var cost=new CultivationExpense{Id=1,FarmId=1,ExpenseDate=start,Amount=10000};
var draft=Invoice(8,100000,0,0);draft.Status=InvoiceStatus.Draft;
var negative=FarmSettlement.Calculate(new[]{Invoice(1,1000,2000,0),draft,Invoice(2,20000,0,0,1)},new[]{cost},p);
Eq(negative.Count,2,"draft excluded");Eq(negative[0].Closing,11000,"negative sale");Eq(negative[1].Recovery,11000,"new loss recovery");
Eq(negative[0].AddedLoss,1000,"single invoice added loss");
Eq(negative[1].AddedLoss,0,"recovery does not create new loss");
foreach(var line in negative) Eq(line.Opening+line.AddedLoss-line.Recovery,line.Closing,"invoice loss reconciliation");
Eq(a.AddedLoss,0,"profitable invoice added loss");
var movement=new FarmPartnerMovement{Id=1,FarmId=1,Day=start,Kind="capital",Amount=20000,PartnerFunded=0,Reference="CAP1"};
var advance=new FarmPartnerMovement{Id=2,FarmId=1,Day=start,Kind="advance",Amount=3000,Reference="ADV1"};
var account=PartnerSettlement.Calculate(new[]{a},new[]{movement,advance},p);
Eq(movement.Effect(p),-10000,"capital 50/50");Eq(account.Last().Balance,-6125,"offset");Eq(a.Distributable,27500,"capital separate");
movement.PartnerFunded=20000;Eq(movement.Effect(p),10000,"partner overfunding");
movement.PartnerFunded=0;advance.FundingAccount="cash";
var personal=new FarmPartnerMovement{Id=3,FarmId=1,Day=start,Kind="obligation",Amount=1000,FundingAccount="personal",Reference="PERS"};
var bank=new FarmPartnerMovement{Id=4,FarmId=1,Day=start,Kind="repayment",Amount=2000,FundingAccount="bank",Reference="BANK"};
var old=new FarmPartnerMovement{Id=5,FarmId=1,Day=start,Kind="advance",Amount=500,Reference="OLD"};
var entries=PartnerSettlement.Calculate(new[]{a},new[]{movement,advance,personal,bank,old},p);
var posted=PartnerLedger.Build(entries,p);
long Net(string code)=>posted.Sum(x=>(x.Credit==code?x.Cents:0)-(x.Debit==code?x.Cents:0));
Eq(Net("203"),entries.Last().Balance*100,"partner ledger reconciliation");
Eq(Net("101"),300000,"cash paid");Eq(Net("102"),-200000,"bank received");
Eq(Net("120"),-2000000,"capital asset");Eq(Net("105"),50000,"unknown funding isolated");
Eq(Net("303"),-687500,"profit allocation not expense");
Eq(posted.Where(x=>x.Debit.StartsWith("5")||x.Credit.StartsWith("5")).Count(),0,"no duplicate expense");
if(posted.Any(x=>x.Cents<=0||x.Debit==x.Credit||!Ledger.Accounts.ContainsKey(x.Debit)||!Ledger.Accounts.ContainsKey(x.Credit)))throw new Exception("Invalid journal posting");
Eq(Ledger.Accounts.Keys.Sum(Net),0,"trial balance net");
Eq(Net("301"),2100000,"owner funding and personal advance");
Eq(Net("304"),1000000,"partner capital allocation");
foreach(var input in new[]{"١٥٬٠٠٠٫٥٠","۱۵۰۰۰.۵۰","15,000.50","15000.5"}){
    if(!FarmSettlement.TryReadAmount(input,out var value))throw new Exception("Rejected "+input);
    Eq(value,15000.50m,"Arabic amount");
}
foreach(var input in new[]{"1,5","١٢٫٣٤٥","-50","1e3","", "99999999999999999999999"})
    if(FarmSettlement.TryReadAmount(input,out _))throw new Exception("Accepted invalid input: "+input);
if(!FarmSettlement.TryReadAmount("٠",out var zero)||zero!=0)throw new Exception("Arabic zero");
Console.WriteLine("Settlement and integrated ledger scenarios passed.");

var outsider=Invoice(20,20000,0,0);
outsider.FarmId=2;
var dateBefore=Invoice(21,20000,0,0,-1);
var unposted=Invoice(22,20000,0,0);
unposted.Status=InvoiceStatus.Cancelled;
var mixedPolicy=PartnerSettlement.Calculate(new[]{a,a with { Invoice=outsider },
    a with { Invoice=dateBefore }, a with { Invoice=unposted }},Array.Empty<FarmPartnerMovement>(),p);
Eq(mixedPolicy.Count,1,"partner statement rejects cross-farm and excluded invoice entries");
var micro=new FarmPartnerMovement{Id=50,FarmId=1,Day=start,Kind="advance",Amount=.005m,FundingAccount="cash"};
var microRepayment=new FarmPartnerMovement{Id=51,FarmId=1,Day=start,Kind="repayment",Amount=.005m,FundingAccount="cash"};
var microEntries=PartnerSettlement.Calculate(Array.Empty<SettlementLine>(),new[]{micro,microRepayment},p);
var microPostings=PartnerLedger.Build(microEntries,p);
Eq(microEntries[0].Balance,-.01m,"historic fractional advance rounded per posting");
Eq(microEntries[1].Balance,0,"historic fractional refund offsets with symmetric cents");
Eq(microPostings[0].Cents,1,"round before posting");

// Legacy capital records can have fractions smaller than a cent. Independently
// reconcile the total asset, each funding source and partner control account.
// The old implementation rounded each difference and could add or lose a cent.
var capitalScenarios=0;
foreach(var ownership in new[]{0m,1m,33.33m,50m,66.67m,99m,100m})
for(var thousandths=1;thousandths<=25;thousandths++)
for(var fundedThousandths=0;fundedThousandths<=thousandths;fundedThousandths++)
{
    var capitalPolicy=new FarmSettlementPolicy{FarmId=1,StartDate=start,OwnerPercent=ownership};
    var capital=new FarmPartnerMovement{Id=1,FarmId=1,Day=start,Kind="capital",Amount=thousandths/1000m,PartnerFunded=fundedThousandths/1000m};
    var statement=PartnerSettlement.Calculate([],new[]{capital},capitalPolicy);
    var journal=PartnerLedger.Build(statement,capitalPolicy);
    long netCredit(string code)=>journal.Sum(x=>(x.Credit==code?x.Cents:0)-(x.Debit==code?x.Cents:0));
    var total=FarmSettlement.Money(capital.Amount);
    var partnerFunding=FarmSettlement.Money(capital.PartnerFunded);
    var partnerCapital=total-FarmSettlement.Money(total*ownership/100m);
    Eq(netCredit("203"),statement.Single().Balance*100m,"fractional capital reconciles to partner statement");
    Eq(-netCredit("120"),total*100m,"capital asset equals rounded total");
    Eq(netCredit("301"),(total-partnerFunding)*100m,"owner funds residual of the same total");
    Eq(netCredit("304"),partnerCapital*100m,"partner capital derived from rounded total");
    Eq(Ledger.Accounts.Keys.Sum(netCredit),0,"capital trial balance");
    capitalScenarios++;
}
Console.WriteLine($"PASS {capitalScenarios} fractional capital, ownership and funding scenarios.");
if(!FarmSettlement.IntegerWords(long.MinValue).StartsWith("سالب ",StringComparison.Ordinal) ||
   FarmSettlement.Words(1_000_000_000_000_000m).Any(char.IsDigit))
    throw new Exception("Amounts must remain in Arabic words at the full supported range.");

// Different fractional partnerships, loss positions and same-day sales. Supply
// records out of order and independently check running balances in integer cents.
var rng = new Random(310);
for (int run = 0; run < 500; run++)
{
    long loss = rng.Next(500_000);
    var policy = new FarmSettlementPolicy
    {
        FarmId = 1, StartDate = start, OpeningLoss = loss / 100m,
        OwnerPercent = run switch { 0 => 0m, 1 => 100m, _ => rng.Next(10_001) / 100m },
        ShareOfPartnerPercent = rng.Next(10_001) / 100m
    };
    var sales = Enumerable.Range(0,100).Select(i =>
        Invoice(i+1, rng.Next(1,600_000)/100m, rng.Next(350_000)/100m, rng.Next(10_000)/100m, i/2)).ToArray();
    var costs = Enumerable.Range(0,50).Select(i => new CultivationExpense
    {
        Id = i+1, FarmId = 1, ExpenseDate = start.AddDays(i), Amount = rng.Next(1,400_000)/100m
    }).ToArray();
    var actual = FarmSettlement.Calculate(sales.Reverse(),costs.Reverse(),policy);
    Eq(actual.Count,sales.Length,"sale count");
    for (int i = 0; i < sales.Length; i++)
    {
        if (i % 2 == 0) loss += (long)(costs[i/2].Amount * 100m);
        var sale = sales[i];
        var line = actual[i];
        long net = (long)((sale.GrossAmount - sale.TotalExpenses - sale.ZakatAmount) * 100m);
        long free = Math.Max(0, net-loss);
        Eq(line.Invoice.Id,sale.Id,"chronological order");
        Eq(line.Opening*100,loss,"loss before sale");
        Eq(line.Recovery*100,Math.Min(Math.Max(net,0),loss),"recovery limit");
        loss = Math.Max(0, loss-net);
        Eq(line.Closing*100,loss,"loss carried");
        Eq(line.Distributable*100,free,"distributable after recovery");
        Eq((line.PrivateRight+line.HalfRight+line.PartnerRight)*100,free,"no rounding imbalance");
        if (line.PrivateRight<0 || line.HalfRight<0 || line.PartnerRight<0)
            throw new Exception("Negative allocation");
    }
    var statement = PartnerSettlement.Calculate(actual,[],policy);
    var journal = PartnerLedger.Build(statement,policy);
    Eq(journal.Sum(x => x.Credit=="203" ? x.Cents : 0L),statement.Last().Balance*100,"partner postings");
}
Console.WriteLine("PASS 50,000 sale settlements across 500 ownership and recovery scenarios.");

namespace SQLite {
[AttributeUsage(AttributeTargets.Class)] public sealed class TableAttribute(string name):Attribute { public string Name {get;}=name; }
[AttributeUsage(AttributeTargets.Property)] public sealed class PrimaryKeyAttribute:Attribute {}
[AttributeUsage(AttributeTargets.Property)] public sealed class AutoIncrementAttribute:Attribute {}
[AttributeUsage(AttributeTargets.Property)] public sealed class IndexedAttribute:Attribute {}
}
namespace QatFarm.Mobile.Models {
public enum InvoiceStatus {Draft,Posted,Cancelled}
public sealed class SalesInvoice {
public long Id{get;set;} public long FarmId{get;set;} public DateTime InvoiceDate{get;set;} public bool IsDeleted{get;set;}
public InvoiceStatus Status{get;set;} public decimal GrossAmount{get;set;} public decimal TotalExpenses{get;set;} public decimal ZakatAmount{get;set;}
public string InvoiceNumber{get;set;}="";
}
public sealed class CultivationExpense {public long Id{get;set;} public long FarmId{get;set;} public DateTime ExpenseDate{get;set;} public bool IsDeleted{get;set;} public decimal Amount{get;set;}}
}
