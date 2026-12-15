using QatFarm.Mobile.Services;
using SQLite;

namespace QatFarm.Mobile.Models;

// These are entitlements, not cash receipts. A partner's current account also
// includes advances, payouts, funding and repayments, and can be negative.
public sealed record DashboardShares(long FarmId, string FarmName, DateTime? StartDate,
    int Agreements, decimal PrivateRight, decimal HalfRight, decimal PartnerRight,
    decimal PartnerBalance, decimal Recovered, decimal PendingZakat)
{
    public decimal OwnerRight => PrivateRight + HalfRight;
    public decimal Distributable => OwnerRight + PartnerRight;
    public static DashboardShares Total(IReadOnlyList<DashboardShares> farms) =>
        new(0, "كل المزارع", null, farms.Sum(f=>f.Agreements),
            farms.Sum(f=>f.PrivateRight), farms.Sum(f=>f.HalfRight), farms.Sum(f=>f.PartnerRight),
            farms.Sum(f=>f.PartnerBalance), farms.Sum(f=>f.Recovered), farms.Sum(f=>f.PendingZakat));

    // Use the same snapshot as the rest of the dashboard. Each agreement has
    // its own start date and loss carry. Never distribute an all-farm net.
    internal static List<DashboardShares> Read(SQLiteConnection db, DateTime today,
        IEnumerable<SalesInvoice> posted, IEnumerable<CultivationExpense> costs)
    {
        var policies = db.Table<FarmSettlementPolicy>().ToList()
            .Where(p=>p.StartDate.Date<=today).ToDictionary(p=>p.FarmId);
        var sales = posted.Where(i=>i.InvoiceDate.Date<=today).ToLookup(i=>i.FarmId);
        var expenses = costs.Where(c=>c.ExpenseDate.Date<=today).ToLookup(c=>c.FarmId);
        var movements = db.Table<FarmPartnerMovement>().ToList()
            .Where(m=>m.Day.Date<=today).ToLookup(m=>m.FarmId);
        var result = new List<DashboardShares>();
        foreach (var farm in db.Table<Farm>().Where(f=>!f.IsDeleted).OrderBy(f=>f.Name).ToList())
        {
            var id=farm.Id;
            var zakat=sales[id].Where(i=>i.ZakatStatus==ZakatPaymentStatus.Pending && i.ZakatAmount>0)
                .Sum(i=>i.ZakatAmount);
            if (!policies.TryGetValue(id, out var policy))
            {
                result.Add(new(id,farm.Name,null,0,0,0,0,0,0,zakat));
                continue;
            }
            var lines = FarmSettlement.Calculate(sales[id],expenses[id],policy);
            var account = PartnerSettlement.Calculate(lines,movements[id],policy);
            result.Add(new(id,farm.Name,policy.StartDate.Date,1,
                lines.Sum(l=>l.PrivateRight),lines.Sum(l=>l.HalfRight),lines.Sum(l=>l.PartnerRight),
                account.LastOrDefault()?.Balance??0,lines.Sum(l=>l.Recovery),zakat));
        }
        return result;
    }
}
