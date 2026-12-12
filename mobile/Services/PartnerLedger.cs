namespace QatFarm.Mobile.Services;

// Derive balanced entries from the same source records as the partner statement.
// No second manual voucher is required; no fictitious cash is created.
public static class PartnerLedger
{
    public static List<Posting> Build(IEnumerable<PartnerEntry> entries,FarmSettlementPolicy policy)
    {
        var result=new List<Posting>();
        foreach(var e in entries)
        {
            void Add(string debit,string credit,decimal amount,string suffix="")
            {
                amount=FarmSettlement.Money(amount);
                if(amount==0)return;
                if(amount<0){(debit,credit)=(credit,debit);amount=-amount;}
                result.Add(new Posting{Day=e.Day.Ticks,Debit=debit,Credit=credit,
                    Cents=checked((long)(amount*100)),
                    Memo="مزرعة "+policy.FarmId+" — "+e.Memo+" — "+e.Reference+suffix});
            }
            if(e.Movement is null){Add("303","203",e.Effect);continue;}
            var m=e.Movement;
            switch(m.Kind)
            {
                case "capital":
                    var allocation=m.CapitalAllocation(policy);
                    Add("120","301",allocation.OwnerFunding," — تمويل المالك الشخصي");
                    Add("120","203",allocation.PartnerFunding," — تمويل الشريك الشخصي");
                    Add("203","304",allocation.PartnerCapital," — تخصيص رأس المال للشريك");
                    break;
                case "opening-credit": Add("301","203",m.Amount);break;
                case "opening-debt": Add("203","301",m.Amount);break;
                case "advance":case "obligation":case "payout":
                    Add("203",m.FundingAccount switch{"cash"=>"101","bank"=>"102","personal"=>"301",_=>"105"},m.Amount);
                    break;
                case "repayment":
                    Add(m.FundingAccount switch{"cash"=>"101","bank"=>"102","personal"=>"302",_=>"105"},"203",m.Amount);
                    break;
                default:throw new InvalidOperationException("نوع سند غير معروف.");
            }
        }
        return result;
    }
}
