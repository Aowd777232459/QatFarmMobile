using SQLite;

namespace QatFarm.Mobile.Services;

[Table("FarmPartnerMovements")]
public sealed class FarmPartnerMovement
{
    [PrimaryKey, AutoIncrement] public long Id { get; set; }
    [Indexed] public long FarmId { get; set; }
    public DateTime Day { get; set; }
    public string Kind { get; set; }="";
    public decimal Amount { get; set; }
    public decimal PartnerFunded { get; set; }
    public string Memo { get; set; }="";
    public string Reference { get; set; }="";
    public string FundingSource { get; set; }="";
    public string FundingAccount { get; set; }="";
    public long UserId { get; set; }
    public (decimal Total, decimal PartnerFunding, decimal OwnerFunding, decimal PartnerCapital)
        CapitalAllocation(FarmSettlementPolicy policy)
    {
        if (Amount<0 || PartnerFunded<0 || PartnerFunded>Amount || policy.OwnerPercent<0 || policy.OwnerPercent>100)
            throw new InvalidOperationException("تمويل التحسين أو نسبة الملكية غير صالحين.");
        // Legacy records may have sub-cent values. Normalize the inputs once,
        // then derive complementary shares from that same total; rounding each
        // difference independently can otherwise create a cent in account 203.
        var total=FarmSettlement.Money(Amount);
        var funded=FarmSettlement.Money(PartnerFunded);
        var partnerCapital=total-FarmSettlement.Money(total*policy.OwnerPercent/100m);
        return (total,funded,total-funded,partnerCapital);
    }
    public decimal Effect(FarmSettlementPolicy p) => Kind switch
    {
        "capital" => CapitalEffect(p),
        "repayment" => Amount,
        "opening-credit" => Amount,
        "opening-debt" or "advance" or "obligation" or "payout" => -Amount,
        _ => throw new InvalidOperationException("نوع حركة غير معروف")
    };
    private decimal CapitalEffect(FarmSettlementPolicy p)
    {
        var allocation=CapitalAllocation(p);
        return allocation.PartnerFunding-allocation.PartnerCapital;
    }
    public string Label => Kind switch
    {
        "capital"=>"تحسين رأسمالي",
        "advance"=>"سلفة شخصية",
        "obligation"=>"التزام شخصي مدفوع عنه",
        "payout"=>"دفعة مستحقات",
        "repayment"=>"رد سلفة / سداد دين",
        "opening-credit"=>"رصيد افتتاحي لصالح الشريك",
        "opening-debt"=>"رصيد افتتاحي مدين على الشريك",
        _=>Kind
    };
}
public sealed record PartnerEntry(DateTime Day,string Memo,string Reference,decimal Effect,decimal Balance,
    FarmPartnerMovement? Movement, long InvoiceId);
public static class PartnerSettlement
{
    public static List<PartnerEntry> Calculate(IEnumerable<SettlementLine> invoices,
        IEnumerable<FarmPartnerMovement> movements,FarmSettlementPolicy policy)
    {
        var data=movements.Where(x=>x.FarmId==policy.FarmId && x.Day.Date>=policy.StartDate.Date)
            .Select(x=>(Day:x.Day.Date,Order:0,Id:x.Id,Memo:x.Label+" — "+x.Memo,Reference:x.Reference,
                Effect:x.Effect(policy),Movement:(FarmPartnerMovement?)x,InvoiceId:0L))
            .Concat(invoices.Where(x=>x.Invoice.FarmId==policy.FarmId &&
                !x.Invoice.IsDeleted && x.Invoice.Status==QatFarm.Mobile.Models.InvoiceStatus.Posted &&
                x.Invoice.InvoiceDate.Date>=policy.StartDate.Date).Select(x=>(Day:x.Invoice.InvoiceDate.Date,Order:1,Id:x.Invoice.Id,
                Memo:"استحقاق الشريك من عائد البيع",Reference:x.Invoice.InvoiceNumber,Effect:x.PartnerRight,
                Movement:(FarmPartnerMovement?)null,InvoiceId:x.Invoice.Id)))
            .OrderBy(x=>x.Day).ThenBy(x=>x.Order).ThenBy(x=>x.Id);
        var balance=0m;var result=new List<PartnerEntry>();
        foreach(var x in data)
        {
            // Round each posting once before accumulating it, as the general ledger uses cents.
            var effect=FarmSettlement.Money(x.Effect);
            balance+=effect;
            result.Add(new(x.Day,x.Memo,x.Reference,effect,balance,x.Movement,x.InvoiceId));
        }
        return result;
    }
}
