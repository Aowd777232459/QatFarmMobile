using SQLite;
using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

public sealed record Balance(string Code, long Open, long Dr, long Cr)
{
    public long EndDr => Math.Max(0, checked(Open + Dr - Cr));
    public long EndCr => Math.Max(0, checked(Cr - Open - Dr));
}

// Both the statements and the integrity check use one consistent SQLite snapshot.
public sealed record GeneralJournal(List<Posting> Period, List<Balance> Balances)
{
    public static GeneralJournal Read(SQLiteConnection db, DateTime from, DateTime until)
    {
        if(from.Date>until.Date) throw new ArgumentException("نهاية فترة المحاسبة تسبق بدايتها.");
        var limit = until.Date == DateTime.MaxValue.Date ? long.MaxValue : until.Date.AddDays(1).Ticks;
        var all = db.Query<Posting>(Ledger.JournalSql, limit);
        var policies = db.Table<FarmSettlementPolicy>().ToList();
        var invoices = db.Table<SalesInvoice>().ToList().Where(i=>i.InvoiceDate.Ticks < limit).ToLookup(i=>i.FarmId);
        var costs = db.Table<CultivationExpense>().ToList().Where(c=>c.ExpenseDate.Ticks < limit).ToLookup(c=>c.FarmId);
        var movements = db.Table<FarmPartnerMovement>().ToList().Where(m=>m.Day.Ticks < limit).ToLookup(m=>m.FarmId);
        decimal partnerDue = 0;
        foreach(var policy in policies)
        {
            var id = policy.FarmId;
            var lines = FarmSettlement.Calculate(invoices[id], costs[id], policy);
            var entries = PartnerSettlement.Calculate(lines, movements[id], policy);
            partnerDue += entries.LastOrDefault()?.Balance ?? 0;
            all.AddRange(PartnerLedger.Build(entries, policy));
        }
        if (all.Any(p => p.Day<=0 || p.Day>DateTime.MaxValue.Ticks || p.Cents<=0 || p.Debit==p.Credit ||
                       !Ledger.Accounts.ContainsKey(p.Debit) || !Ledger.Accounts.ContainsKey(p.Credit)))
            throw new InvalidDataException("قيد غير صالح في اليومية.");
        var period = all.Where(x=>x.Day>=from.Date.Ticks).OrderBy(x=>x.Day).ThenBy(x=>x.Memo,StringComparer.Ordinal).ToList();
        var balances = Ledger.Accounts.Keys.Order().Select(code => new Balance(code,
            all.Where(x=>x.Day<from.Date.Ticks).Sum(x=>x.Debit==code?x.Cents:x.Credit==code?-x.Cents:0L),
            period.Where(x=>x.Debit==code).Sum(x=>x.Cents),period.Where(x=>x.Credit==code).Sum(x=>x.Cents))).ToList();
        var partner = balances.Single(b=>b.Code=="203");
        if(balances.Sum(b=>b.Open)!=0 || balances.Sum(b=>b.Dr)!=balances.Sum(b=>b.Cr) ||
           balances.Sum(b=>b.EndDr)!=balances.Sum(b=>b.EndCr) || partner.EndCr-partner.EndDr!=partnerDue*100)
            throw new InvalidDataException("تعذرت مطابقة الأستاذ مع ميزان المراجعة أو جاري الشريك.");
        return new(period, balances);
    }
}
