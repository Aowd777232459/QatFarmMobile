using SQLite;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;

namespace QatFarm.Mobile.Data;

public static class Integrity
{
    public const int Version=312;
    public static void Schema(SQLiteConnection db)
    {
        if(db.ExecuteScalar<int>("PRAGMA user_version")>Version)
            throw new InvalidDataException("هذه النسخة من إصدار أحدث. حدّث التطبيق أولاً.");
        if(db.ExecuteScalar<string>("PRAGMA integrity_check")!="ok")
            throw new InvalidDataException("ملف قاعدة البيانات تالف.");
        foreach(var table in new[]{"AppUsers","Farms","Customers","Creditors","SalesInvoices","SalesInvoiceItems",
            "InvoiceExpenses","CultivationExpenses","CustomerPayments","CultivationDebtPayments",
            "CultivationExpenseTypes","QatTypes","DailyExpenseTypes","AuditLogs","SystemSettings"})
            if(db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?",table)!=1)
                throw new InvalidDataException("جدول مفقود في النسخة الاحتياطية · "+table);
        if(db.ExecuteScalar<int>("SELECT COUNT(*) FROM AppUsers WHERE Role=0 AND IsActive=1 AND IsDeleted=0 AND length(PasswordHash)>0 AND length(PasswordSalt)>0")==0)
            throw new InvalidDataException("لا يوجد مدير نشط في النسخة.");
        var administrators=db.Query<AppUser>("SELECT PasswordHash,PasswordSalt FROM AppUsers WHERE Role=0 AND IsActive=1 AND IsDeleted=0 AND length(PasswordHash)=44 AND length(PasswordSalt) BETWEEN 24 AND 88");
        if(!administrators.Any(HasUsableCredentials))
            throw new InvalidDataException("بيانات دخول المدير في النسخة غير صالحة.");
    }

    private static bool HasUsableCredentials(AppUser user)
    {
        try{return Convert.FromBase64String(user.PasswordHash).Length==32 && Convert.FromBase64String(user.PasswordSalt).Length is >=16 and <=64;}
        catch(FormatException){return false;}
    }

    // A SQL comparison against NULL yields NULL, not true. Check raw storage
    // before arithmetic or ORM conversion so missing numbers cannot pass as zero.
    private static void StorageValues(SQLiteConnection db)
    {
        Type[] types=[typeof(AppUser),typeof(Farm),typeof(Customer),typeof(Creditor),
            typeof(CultivationExpenseType),typeof(CultivationExpense),typeof(CultivationDebtPayment),
            typeof(QatType),typeof(DailyExpenseType),typeof(SalesInvoice),typeof(SalesInvoiceItem),
            typeof(InvoiceExpense),typeof(CustomerPayment),typeof(LedgerVoucher),
            typeof(FarmSettlementPolicy),typeof(FarmPartnerMovement)];
        static string Q(string name)=>"\""+name.Replace("\"","\"\"")+"\"";
        foreach(var type in types)
        {
            var map=db.GetMapping(type);
            var bad=new List<string>();
            foreach(var column in map.Columns)
            {
                var property=type.GetProperty(column.PropertyName)!;
                var nullable=Nullable.GetUnderlyingType(property.PropertyType);
                var valueType=nullable??property.PropertyType;
                var name=Q(column.Name);
                if(valueType.IsValueType && nullable is null)bad.Add(name+" IS NULL");
                string? invalid=valueType==typeof(bool)?$"{name} NOT IN (0,1)":
                    valueType.IsEnum?$"{name} NOT IN ({string.Join(',',Enum.GetValues(valueType).Cast<object>().Select(Convert.ToInt64))})":
                    valueType==typeof(DateTime)?$"typeof({name})<>'integer' OR {name}<=0 OR {name}>{DateTime.MaxValue.Ticks}":
                    valueType==typeof(decimal)?$"typeof({name}) NOT IN ('real','integer') OR ABS({name})>92233720368547758":
                    valueType==typeof(int)?$"typeof({name})<>'integer' OR {name}<-2147483648 OR {name}>2147483647":
                    valueType==typeof(long)?$"typeof({name})<>'integer'":null;
                if(invalid is not null)bad.Add($"({name} IS NOT NULL AND ({invalid}))");
                if(column.IsPK)
                    bad.Add(valueType==typeof(string)?$"{name} IS NULL OR length(trim({name}))=0":$"{name}<=0");
            }
            if(db.ExecuteScalar<int>($"SELECT EXISTS(SELECT 1 FROM {Q(map.TableName)} WHERE {string.Join(" OR ",bad)})")!=0)
                throw new InvalidDataException("قيمة مفقودة أو غير صالحة في جدول · "+map.TableName);
        }
    }

    public static void Financial(SQLiteConnection db)
    {
        StorageValues(db);
        void Require(string query,string message)
        {
            if(db.ExecuteScalar<int>("SELECT EXISTS("+query+")")!=0)
                throw new InvalidDataException("تعذر التحقق من البيانات · "+message);
        }
        Require("""
            SELECT 1 FROM SalesInvoiceItems t LEFT JOIN SalesInvoices i ON i.Id=t.InvoiceId
            LEFT JOIN QatTypes q ON q.Id=t.QatTypeId
            WHERE t.IsDeleted=0 AND (i.Id IS NULL OR q.Id IS NULL OR t.Quantity<=0 OR t.UnitPrice<=0
            OR ABS(t.TotalPrice-t.Quantity*t.UnitPrice)>=0.005)
            ""","أصناف الفواتير");
        Require("""
            SELECT 1 FROM InvoiceExpenses e LEFT JOIN SalesInvoices i ON i.Id=e.InvoiceId
            LEFT JOIN DailyExpenseTypes t ON t.Id=e.ExpenseTypeId
            WHERE e.IsDeleted=0 AND (i.Id IS NULL OR t.Id IS NULL OR e.Amount<=0)
            ""","مصروفات الفواتير");
        Require("""
            SELECT 1 FROM SalesInvoices i LEFT JOIN Farms f ON f.Id=i.FarmId
            LEFT JOIN Customers c ON c.Id=i.CustomerId
            WHERE i.IsDeleted=0 AND i.Status=1 AND
            (f.Id IS NULL OR (i.CustomerId IS NOT NULL AND c.Id IS NULL) OR i.GrossAmount IS NULL OR i.GrossAmount<=0
            OR length(trim(i.InvoiceNumber))=0 OR i.AmountPaid<0 OR i.AmountDue<0 OR i.TotalExpenses<0
            OR i.ZakatAmount<0 OR i.ZakatPercent<0 OR i.ZakatPercent>100
            OR (i.ZakatStatus=2 AND i.ZakatAmount>=0.005)
            OR (i.AmountDue>=0.005 AND i.CustomerId IS NULL)
            OR i.PaymentStatus<>CASE WHEN i.AmountDue<0.005 THEN 2 WHEN i.AmountPaid<0.005 THEN 0 ELSE 1 END
            OR (i.InitialCash IS NOT NULL AND (i.InitialCash<0 OR i.PaymentMethod<>3))
            OR ABS(i.GrossAmount-i.AmountPaid-i.AmountDue)>=0.005
            OR ABS(i.NetAmount-i.GrossAmount+i.TotalExpenses+i.ZakatAmount)>=0.005
            OR ABS(i.GrossAmount-IFNULL((SELECT SUM(TotalPrice) FROM SalesInvoiceItems WHERE InvoiceId=i.Id AND IsDeleted=0),0))>=0.005
            OR ABS(i.TotalExpenses-IFNULL((SELECT SUM(Amount) FROM InvoiceExpenses WHERE InvoiceId=i.Id AND IsDeleted=0),0))>=0.005
            OR i.AmountPaid+0.004<IFNULL(i.InitialCash,0)+IFNULL((SELECT SUM(Amount) FROM CustomerPayments WHERE SalesInvoiceId=i.Id AND IsDeleted=0),0))
            ""","إجماليات الفواتير أو التحصيل");
        Require("""
            SELECT 1 FROM CustomerPayments p LEFT JOIN Customers c ON c.Id=p.CustomerId
            LEFT JOIN SalesInvoices i ON i.Id=p.SalesInvoiceId
            WHERE p.IsDeleted=0 AND (c.Id IS NULL OR p.Amount<=0 OR (p.SalesInvoiceId IS NOT NULL AND
                (i.Id IS NULL OR i.IsDeleted<>0 OR i.Status<>1 OR i.CustomerId IS NOT p.CustomerId
                 OR p.PaymentDate/864000000000<i.InvoiceDate/864000000000)))
            ""","سندات العملاء");
        Require("""
            SELECT 1 FROM CultivationExpenses e LEFT JOIN Farms f ON f.Id=e.FarmId
            LEFT JOIN Creditors c ON c.Id=e.CreditorId LEFT JOIN CultivationExpenseTypes t ON t.Id=e.ExpenseTypeId
            WHERE e.IsDeleted=0 AND (f.Id IS NULL OR t.Id IS NULL OR (e.CreditorId IS NOT NULL AND c.Id IS NULL) OR e.Amount<=0 OR e.PaidAmount<0 OR e.PaidAmount>e.Amount
            OR e.PaidAmount+0.004<IFNULL((SELECT SUM(Amount) FROM CultivationDebtPayments WHERE CultivationExpenseId=e.Id AND IsDeleted=0),0))
            ""","مصاريف التربية");
        Require("""
            SELECT 1 FROM CultivationDebtPayments p LEFT JOIN CultivationExpenses e ON e.Id=p.CultivationExpenseId
            WHERE p.IsDeleted=0 AND (e.Id IS NULL OR e.IsDeleted<>0 OR p.Amount<=0 OR e.CreditorId IS NOT p.CreditorId
                OR p.PaymentDate/864000000000<e.ExpenseDate/864000000000)
            ""","سندات الدائنين");
        Require("""
            SELECT 1 FROM FarmPartnerMovements m LEFT JOIN FarmSettlementPolicies p ON p.FarmId=m.FarmId
            WHERE p.FarmId IS NULL OR m.Day<p.StartDate OR m.Amount<=0 OR m.PartnerFunded<0 OR m.PartnerFunded>m.Amount
                OR m.Kind NOT IN ('capital','repayment','opening-credit','opening-debt','advance','obligation','payout')
            ""","حركات الشريك");
        Require("SELECT 1 FROM FarmSettlementPolicies p LEFT JOIN Farms f ON f.Id=p.FarmId WHERE f.Id IS NULL OR p.StartDate IS NULL","إعدادات التصفية");
        Require("SELECT 1 FROM Customers WHERE CreditLimit<0","الحد الائتماني للعملاء");
        foreach(var v in db.Table<LedgerVoucher>())
            if(v.Cents<=0 || v.Debit==v.Credit || !Ledger.ManualAccounts.Contains(v.Debit) || !Ledger.ManualAccounts.Contains(v.Credit))
                throw new InvalidDataException("سند يدوي غير صالح.");
        GeneralJournal.Read(db,DateTime.MinValue,DateTime.MaxValue);
    }
}
