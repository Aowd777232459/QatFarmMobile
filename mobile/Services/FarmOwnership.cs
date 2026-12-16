using System.Globalization;
using QatFarm.Mobile.Models;
using SQLite;

namespace QatFarm.Mobile.Services;

public static class FarmOwnership
{
    public static FarmSettlementPolicy Private(DateTime start, decimal loss = 0) =>
        new() { OwnerPercent = 100, StartDate = start.Date, OpeningLoss = loss };

    public static FarmSettlementPolicy Shared(DateTime start, decimal partnerPercent, decimal loss = 0)
    {
        if (partnerPercent is <= 0 or >= 100 || partnerPercent != decimal.Round(partnerPercent, 2))
            throw new InvalidOperationException("أدخل نسبة الشريك أكبر من صفر وأقل من 100 بمنزلتين عشريتين كحد أقصى.");
        // The percentage is final. Do not halve the partner's share a second time.
        return new() { OwnerPercent = 100 - partnerPercent, ShareOfPartnerPercent = 0,
            StartDate = start.Date, OpeningLoss = loss };
    }

    public static string Summary(this FarmSettlementPolicy policy)
    {
        if (policy.OwnerPercent == 100) return "ملك خاص · المالك 100٪";
        var partner = (100 - policy.OwnerPercent) * (100 - policy.ShareOfPartnerPercent) / 100;
        static string P(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture) + "٪";
        return (policy.ShareOfPartnerPercent == 0 ? "شراكة" : "ملكية ومناصفة") +
            " · المالك " + P(100 - partner) + " · الشريك " + P(partner);
    }
}

// Compute the opening loss only when the farm, date or document changes.
// A new invoice follows all previously posted sales of the same day.
public sealed record SaleBasis(long FarmId, long InvoiceId, DateTime Day, DateTime Start,
    decimal OwnerPercent, decimal ShareOfPartnerPercent, decimal Opening)
{
    internal static SaleBasis? Read(SQLiteConnection db, long farmId, long id, DateTime date)
    {
        var policy = db.Find<FarmSettlementPolicy>(farmId);
        if (policy == null || date.Date < policy.StartDate.Date) return null;
        var draft = new SalesInvoice { Id=id == 0 ? long.MaxValue : id, FarmId=farmId,
            InvoiceDate=date.Date, Status=InvoiceStatus.Posted };
        var end = date.Date.AddDays(1);
        var sales = db.Table<SalesInvoice>().Where(i=>i.FarmId==farmId && i.Id!=id && i.InvoiceDate<end).ToList();
        var costs = db.Table<CultivationExpense>().Where(c=>c.FarmId==farmId && c.ExpenseDate<end).ToList();
        var line = FarmSettlement.Calculate(sales.Append(draft), costs, policy).Single(x=>x.Invoice==draft);
        return new(farmId,id,date.Date,policy.StartDate.Date,policy.OwnerPercent,policy.ShareOfPartnerPercent,line.Opening);
    }

    public FarmSettlementPolicy Policy => new() { FarmId=FarmId, StartDate=Start,
        OwnerPercent=OwnerPercent, ShareOfPartnerPercent=ShareOfPartnerPercent };
    public SettlementLine Preview(InvoiceEditorModel model) =>
        FarmSettlement.Allocate(new SalesInvoice { GrossAmount=model.GrossAmount,
            TotalExpenses=model.TotalExpenses, ZakatAmount=model.ZakatAmount }, Opening, Policy);
}
