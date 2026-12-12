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
var statementData=new[]{
    new Posting{Day=1,Memo="capital",Debit="101",Credit="301",Cents=100},
    new Posting{Day=2,Memo="receipt",Debit="101",Credit="110",Cents=40},
    new Posting{Day=2,Memo="payment",Debit="201",Credit="101",Cents=20},
    new Posting{Day=2,Memo="bank",Debit="102",Credit="110",Cents=200},
    new Posting{Day=3,Memo="next day",Debit="101",Credit="110",Cents=300}};
var cashStatement=Ledger.AccountStatement(statementData,"101",2,3);
Eq(cashStatement.Opening,100,"cash statement opening");
Eq(cashStatement.Debit,40,"cash statement debit");
Eq(cashStatement.Credit,20,"cash statement credit");
Eq(cashStatement.Rows.Count,2,"other account and next day excluded");
Eq(cashStatement.Rows[0].Running,80,"cash statement running after payment");
Eq(cashStatement.Rows[1].Running,120,"cash statement running after receipt");
Eq(cashStatement.Closing,120,"cash statement closing");
Console.WriteLine("Settlement and integrated ledger scenarios passed.");

namespace SQLite {
[AttributeUsage(AttributeTargets.Class)] public sealed class TableAttribute(string name):Attribute {}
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