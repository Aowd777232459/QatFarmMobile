using SQLite;

namespace QatFarm.Mobile.Services;

public sealed class Posting
{
    public long Day { get; set; }
    public string Memo { get; set; } = "";
    public string Debit { get; set; } = "";
    public string Credit { get; set; } = "";
    public long Cents { get; set; }
}

[Table("LedgerVouchers")]
public sealed class LedgerVoucher
{
    [PrimaryKey] public string Id { get; set; } = "";
    public long Day { get; set; }
    public string Memo { get; set; } = "";
    public string Debit { get; set; } = "";
    public string Credit { get; set; } = "";
    public long Cents { get; set; }
    public long UserId { get; set; }
}

public static class Ledger
{
    // Keep each entered amount well below the signed-cent and SQLite REAL limits.
    // Running totals are checked separately so an overflow never becomes a balance.
    public const decimal MaximumAmount = 9999999999999m;

    public static readonly IReadOnlyDictionary<string,string> Accounts = new Dictionary<string,string>
    {
        ["101"]="الصندوق", ["102"]="البنك", ["103"]="مقبوضات غير مفصلة",
        ["105"]="حركات شريك تحتاج مطابقة مصدر التمويل", ["120"]="التحسينات الرأسمالية", ["203"]="جاري الشريك", ["303"]="توزيعات العائد للشريك", ["304"]="رأس مال الشريك", ["110"]="ذمم العملاء", ["201"]="ذمم الدائنين", ["202"]="زكاة مستحقة",
        ["301"]="رأس المال والأرصدة الافتتاحية", ["302"]="مسحوبات المالك",
        ["401"]="مبيعات المحصول", ["402"]="إيرادات أخرى", ["501"]="مصروفات البيع",
        ["502"]="مصروفات الزراعة", ["503"]="مصروف الزكاة", ["504"]="مصروفات عامة"
    };

    // Control accounts are reconciled to their operational documents.
    public static readonly string[] ManualAccounts = ["101","102","301","302","402","504"];

    public const string JournalSql = """
    WITH invoices AS (
      SELECT * FROM SalesInvoices WHERE IsDeleted=0 AND Status=1
    ), expenses AS (
      SELECT * FROM CultivationExpenses WHERE IsDeleted=0
    ), receipts AS (
      SELECT p.*, CAST(ROUND(p.Amount*100) AS INTEGER) AS minor FROM CustomerPayments p
      WHERE p.IsDeleted=0 AND (p.SalesInvoiceId IS NULL OR EXISTS
        (SELECT 1 FROM invoices i WHERE i.Id=p.SalesInvoiceId))
    ), payments AS (
      SELECT p.*, CAST(ROUND(p.Amount*100) AS INTEGER) AS minor FROM CultivationDebtPayments p
      JOIN expenses e ON e.Id=p.CultivationExpenseId WHERE p.IsDeleted=0
    ), lines (Day,Memo,Debit,Credit,Cents) AS (
      SELECT CreatedAt,'افتتاحي العميل '||Name,'110','301',ROUND(OpeningBalance*100) FROM Customers WHERE IsDeleted=0
      UNION ALL SELECT InvoiceDate,'فاتورة '||InvoiceNumber,'110','401',ROUND(GrossAmount*100) FROM invoices
      UNION ALL SELECT InvoiceDate,'قبض فاتورة '||InvoiceNumber,
        CASE WHEN PaymentMethod=0 THEN '101' WHEN PaymentMethod=1 OR InitialCash IS NOT NULL THEN '102' ELSE '103' END,'110',
        ROUND(AmountPaid*100)-COALESCE(ROUND(InitialCash*100),0)-COALESCE((SELECT SUM(minor) FROM receipts WHERE SalesInvoiceId=i.Id),0) FROM invoices i
      UNION ALL SELECT InvoiceDate,'نقدي مختلط '||InvoiceNumber,'101','110',ROUND(InitialCash*100) FROM invoices WHERE InitialCash IS NOT NULL
      UNION ALL SELECT PaymentDate,'سند قبض '||Id,CASE PaymentMethod WHEN 1 THEN '102' WHEN 0 THEN '101' ELSE '103' END,'110',minor FROM receipts
      UNION ALL SELECT InvoiceDate,'مصروف بيع '||InvoiceNumber,'501','101',ROUND(TotalExpenses*100) FROM invoices
      UNION ALL SELECT InvoiceDate,'زكاة فاتورة '||InvoiceNumber,'503','202',ROUND(ZakatAmount*100) FROM invoices WHERE ZakatStatus<>2
      UNION ALL SELECT COALESCE(ZakatPaidAt,InvoiceDate),'سداد زكاة '||InvoiceNumber,'202','101',ROUND(ZakatAmount*100) FROM invoices WHERE ZakatStatus=1
      UNION ALL SELECT ExpenseDate,'تكلفة زراعة '||Id,'502','201',ROUND(Amount*100) FROM expenses
      UNION ALL SELECT ExpenseDate,'دفع أولي للزراعة '||Id,'201','101',
        ROUND(PaidAmount*100)-COALESCE((SELECT SUM(minor) FROM payments WHERE CultivationExpenseId=e.Id),0) FROM expenses e
      UNION ALL SELECT PaymentDate,'سداد دائن '||Id,'201',CASE PaymentMethod WHEN 1 THEN '102' ELSE '101' END,minor FROM payments
      UNION ALL SELECT Day,Memo,Debit,Credit,Cents FROM LedgerVouchers
    )
    SELECT Day,Memo,CASE WHEN Cents<0 THEN Credit ELSE Debit END AS Debit,
      CASE WHEN Cents<0 THEN Debit ELSE Credit END AS Credit,CAST(ABS(Cents) AS INTEGER) AS Cents
    FROM lines WHERE Cents<>0 AND Day < ? ORDER BY Day,Memo
    """;
}
