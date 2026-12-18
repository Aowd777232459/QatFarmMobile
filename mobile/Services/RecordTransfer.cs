using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using SQLite;

namespace QatFarm.Mobile.Services;

// Offline, signed interchange for historical cash sales and their cultivation expenses.
// No database, login, opening balance, policy, SQL or executable is accepted as input.
public sealed class RecordTransfer
{
    private const string PublicKey = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEApVcm9eg98d37JW3R17t/WrYXZg+BRzbDhv2+HY2RuuRSqGHa2E6tGJlSZao2770bY4RiRM62w2+vcK3WuiaoOe16qUgskzKQ9+HRXj9L19V6mnKRz0Ihux3FusbXKDkkyzktLiQ1K8A5l/Wvulax5mw5yOFitJLO38uqoXZXiV1d4qX6m8SMZU6sVndyGpGcF2/HxkIr1vFUUOH1Z1lQLruYMNZiHllfHEuK6/uBcmVaD/wTUH355TKTpxS3c0DMFn79tKMPGzZSVo3oOE2Cqki09w/qe4h1QKakwThLBOGvgYHgw6Z5nlvWCIdlIJ9MubeLEvz6Q0DQ2M31pJQxPSUZZC4JlnxD+Rmzx95ImfsxOHgzI+ZSmPW+HfRGHKqH7jdLELmeJkGWItHEomb88SINlPkvCRu5HnFcz1gz5Dejg3FDWBWmz3+5XRRm3TnyPzAdl6LPWzErLnFXdvDPAtequR7AaXCpYtJ55GmzcTisoUNFE4WAEK2g/TMXm/+JAgMBAAE=";
    private const int Limit=512*1024, SignatureLength=384;
    private sealed record Item(string Name,int Qty,decimal Price);
    private sealed record Cost(string Name,decimal Amount,string? Note);
    private sealed record Sale(int Page,string Num,DateTime Day,string? Buyer,string? Phone,
        Item[] Items,Cost[] Costs,decimal Gross,decimal Zakat,decimal Expenses,decimal Net,
        decimal Paid,decimal Due,DateTime? PaidDate,string? Ref);
    private sealed record Expense(string Kind,decimal Amount,decimal Paid,decimal Remaining,
        string? Creditor,string? Note,string Ref,DateTime Day,DateTime? Due);
    private sealed record Batch(int Version,string Farm,int Year,Sale[] Sales,Expense[] Expenses);
    private readonly Batch batch;
    public string FarmName=>batch.Farm;
    public bool MatchesFarm(string name)=>Normal(name)==Normal(FarmName);
    public int Year=>batch.Year;
    public int Sales=>batch.Sales.Length;
    public int Costs=>batch.Expenses.Length;
    public string Digest {get;}
    public decimal Profit=>batch.Sales.Sum(x=>x.Net)-batch.Expenses.Sum(x=>x.Amount);
    public decimal Gross=>batch.Sales.Sum(x=>x.Gross);
    public decimal Cultivation=>batch.Expenses.Sum(x=>x.Amount);

    private RecordTransfer(Batch data,string digest){batch=data;Digest=digest;}
    public static async Task<RecordTransfer> ReadAsync(Stream input)
    {
        var data=new byte[Limit+1];
        int n=await input.ReadAtLeastAsync(data,data.Length,false);
        using var rsa=RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey),out _);
        return Decode(data.AsSpan(0,n),rsa);
    }

    internal static RecordTransfer Decode(ReadOnlySpan<byte> bytes,RSA key)
    {
        ReadOnlySpan<byte> prefix="AWAD-RECORDS-1\n"u8;
        if(bytes.Length>Limit || bytes.Length<=prefix.Length+SignatureLength || !bytes.StartsWith(prefix) ||
            !key.VerifyData(bytes[..^SignatureLength],bytes[^SignatureLength..],HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("اختر ملف النقل الأصلي بامتداد awad. تعذّر التحقق من التوقيع.");
        var b=JsonSerializer.Deserialize<Batch>(bytes[prefix.Length..^SignatureLength],new JsonSerializerOptions{
            PropertyNamingPolicy=JsonNamingPolicy.CamelCase, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters=true, RespectNullableAnnotations=true,MaxDepth=8
        })??throw new InvalidDataException();
        static bool Money(decimal n)=>n>=0&&n<=Ledger.MaximumAmount&&decimal.Round(n,2)==n;
        static void Verify(bool ok){if(!ok)throw new InvalidDataException("بيانات النقل أو مجاميع المستندات غير متطابقة.");}
        static bool Text(string? s)=>!string.IsNullOrWhiteSpace(s)&&s.Length<=150&&s==s.Trim();
        Verify(b.Version==1&&Text(b.Farm)&&b.Year is >=1900 and <=9998&&b.Sales.Length is >0 and <=500&&b.Expenses.Length<=1000);
        var numbers=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in b.Sales)
        {
            Verify(Text(s.Num)&&numbers.Add(s.Num)&&s.Day==s.Day.Date&&s.Day.Year==b.Year&&s.Items.Length>0&&
                s.Items.All(i=>Text(i.Name)&&i.Qty>0&&Money(i.Price)&&i.Price>0)&&
                s.Costs.All(e=>Text(e.Name)&&Money(e.Amount)&&e.Amount>0)&&
                Money(s.Gross)&&s.Gross==s.Paid&&s.Due==0&&s.Gross==s.Items.Sum(i=>i.Price*i.Qty)&&
                s.Expenses==s.Costs.Sum(e=>e.Amount)&&s.Zakat==ArabicNumbers.Zakat(s.Gross,s.Expenses,5,false)&&
                s.Net==s.Gross-s.Expenses-s.Zakat&&(s.PaidDate==null||s.PaidDate>=s.Day&&s.Zakat>0));
        }
        foreach(var e in b.Expenses)
            Verify(Text(e.Ref)&&numbers.Add(e.Ref)&&Text(e.Kind)&&e.Day==e.Day.Date&&e.Day.Year==b.Year&&
                e.Amount>0&&Money(e.Amount)&&Money(e.Paid)&&Money(e.Remaining)&&e.Amount==e.Paid+e.Remaining&&
                (e.Remaining>0?Text(e.Creditor)&&e.Due>=e.Day:e.Creditor==null&&e.Due==null));
        return new(b,Convert.ToHexString(SHA256.HashData(bytes)));
    }

    public sealed record Plan(string Digest,string State,long FarmId,string Destination,int NewSales,int NewCosts,
        decimal AddedDebt,string Agreement,bool Automatic)
    {
        public bool Complete=>NewSales+NewCosts==0;
    }
    private sealed record Pending(Plan Summary,List<Sale> Sales,List<Expense> Costs);
    private static string Normal(string? text)=>string.Concat((text??"").Normalize().Where(c=>!char.IsWhiteSpace(c)&&c!='ـ'))
        .Replace('ة','ه').Replace('أ','ا').Replace('إ','ا').Replace('آ','ا');
    private static void Require(bool ok,string message){if(!ok)throw new InvalidOperationException(message);}

    private static bool HasSale(SQLiteConnection c,long farm,Sale s)
    {
        var matches=c.Query<SalesInvoice>("SELECT * FROM SalesInvoices WHERE upper(trim(InvoiceNumber))=upper(?)",s.Num);
        if(matches.Count==0)
        {
            Require(c.ExecuteScalar<int>("SELECT COUNT(*) FROM SalesInvoices WHERE FarmId=? AND IsDeleted=0 AND Status=1 AND InvoiceDate>=? AND InvoiceDate<? AND ABS(GrossAmount-?)<0.005",
                farm,s.Day,s.Day.AddDays(1),s.Gross)==0,"توجد فاتورة بنفس التاريخ والمبلغ برقم آخر. راجع "+s.Num);
            return false;
        }
        var x=matches[0];
        var error="تختلف بيانات فاتورة مسجلة أو مزرعتها. راجع "+s.Num;
        Require(matches.Count==1&&x.FarmId==farm&&!x.IsDeleted&&x.Status==InvoiceStatus.Posted&&x.InvoiceDate.Date==s.Day&&
            x.PaymentMethod==PaymentMethod.Cash&&x.AmountPaid==s.Paid&&x.AmountDue==0&&x.GrossAmount==s.Gross&&
            x.NetAmount==s.Net&&x.TotalExpenses==s.Expenses&&x.ZakatAmount==s.Zakat&&x.ZakatPercent==5&&
            (s.PaidDate==null||x.ZakatStatus==ZakatPaymentStatus.Paid),error);
        var items=c.Table<SalesInvoiceItem>().Where(a=>a.InvoiceId==x.Id&&!a.IsDeleted).ToList();
        var costs=c.Table<InvoiceExpense>().Where(a=>a.InvoiceId==x.Id&&!a.IsDeleted).ToList();
        Require(items.Select(i=>(Normal(c.Find<QatType>(i.QatTypeId)?.Name),i.Quantity,i.UnitPrice)).Order()
            .SequenceEqual(s.Items.Select(i=>(Normal(i.Name),i.Qty,i.Price)).Order())&&
            costs.Select(i=>(Normal(c.Find<DailyExpenseType>(i.ExpenseTypeId)?.Name),i.Amount)).Order()
            .SequenceEqual(s.Costs.Select(i=>(Normal(i.Name),i.Amount)).Order()),error);
        return true;
    }

    private static bool HasExpense(SQLiteConnection c,long farm,Expense e)
    {
        var matches=c.Query<CultivationExpense>("SELECT * FROM CultivationExpenses WHERE upper(trim(ReceiptNumber))=upper(?)",e.Ref);
        if(matches.Count==0)
        {
            Require(c.ExecuteScalar<int>("SELECT COUNT(*) FROM CultivationExpenses WHERE FarmId=? AND IsDeleted=0 AND ExpenseDate>=? AND ExpenseDate<? AND (ABS(Amount-?)<0.005 OR (PaidAmount>0 AND ABS(PaidAmount-?)<0.005))",
                farm,e.Day,e.Day.AddDays(1),e.Amount,e.Paid)==0,"يوجد مصروف بنفس التاريخ والمبلغ أو الدفعة برقم آخر. راجع "+e.Ref);
            return false;
        }
        var x=matches[0];
        Require(matches.Count==1&&x.FarmId==farm&&!x.IsDeleted&&x.ExpenseDate.Date==e.Day&&x.Amount==e.Amount&&
            x.PaidAmount>=e.Paid&&x.PaidAmount<=e.Amount&&Normal(c.Find<CultivationExpenseType>(x.ExpenseTypeId)?.Name)==Normal(e.Kind)&&
            Normal(x.CreditorId is long id?c.Find<Creditor>(id)?.Name:null)==Normal(e.Creditor),
            "تختلف بيانات سند تربية مسجل أو مزرعته. راجع "+e.Ref);
        return true;
    }

    private Pending Inspect(SQLiteConnection c,AppSession session,long? selected)
    {
        session.RequireAdministrator(c);
        var farms=c.Table<Farm>().ToList();
        var match=farms.Where(f=>Normal(f.Name)==Normal(FarmName)).ToList();
        if(selected==null)
        {
            Require(match.Count<=1,"توجد أكثر من مزرعة بالاسم نفسه. اختر المزرعة المطابقة.");
            selected=match.FirstOrDefault()?.Id??0;
        }
        long id=selected.Value;
        var f=farms.FirstOrDefault(x=>x.Id==id);
        Require(id==0||f is {IsDeleted:false,IsActive:true},"اختر مزرعة نشطة.");
        Require(match.Count==0||match.Any(x=>x.Id==id),"يوجد سجل باسم المزرعة. راجع المزرعة المطابقة قبل النقل.");
        var sales=batch.Sales.Where(x=>!HasSale(c,id,x)).ToList();
        var costs=batch.Expenses.Where(x=>!HasExpense(c,id,x)).ToList();
        var policy=c.Find<FarmSettlementPolicy>(id);
        var start=new DateTime(Year,1,1);
        if(costs.Count>0 && id>0)
        {
            var previous=c.Table<CultivationExpense>().Where(x=>x.FarmId==id&&!x.IsDeleted&&x.ExpenseDate>=start).ToList()
                .Where(x=>x.ExpenseDate.Year==Year).ToList();
            Require(!previous.Any(x=>x.Amount==Cultivation)&&previous.Sum(x=>x.Amount)!=Cultivation,
                "يوجد مبلغ تربية يطابق الإجمالي السنوي. راجعه منعًا لخصمه مرتين.");
            Require(policy==null||policy.OpeningLoss!=Cultivation||policy.StartDate>costs.Max(e=>e.Day),
                "الرصيد الافتتاحي يطابق تربية السنة. راجع الازدواج قبل النقل.");
        }
        var agreement=policy==null?"لم تُحدّد الملكية. لن توزّع الحصص قبل اعتماد الاتفاق.":
            policy.Summary()+" من "+policy.StartDate.ToString("yyyy/MM/dd")+" · خسائر افتتاحية "+ArabicNumbers.Money(policy.OpeningLoss)+
            ". سيعاد احتساب حصص الفترة وجاري الشريك. راجع أي توزيع سابق.";
        // Automatic application is limited to an empty installation or the exact
        // invoice-only import. Other destinations require an explicit choice.
        bool empty=farms.Count==0&&c.Table<SalesInvoice>().Count()==0&&c.Table<CultivationExpense>().Count()==0;
        bool known=farms.Count==1&&match.Count==1&&sales.Count==0&&policy==null&&
            c.Table<SalesInvoice>().Count()==Sales&&c.Table<CultivationExpense>().Count()==0&&
            batch.Sales.All(s=>c.ExecuteScalar<int>("SELECT COUNT(*) FROM SalesInvoices WHERE InvoiceNumber=? AND Notes=?",s.Num,"من تقرير فواتير "+FarmName+" "+Year+"، صفحة "+s.Page)==1);
        var plan=new Plan(Digest,PhoneSync.FinancialState(c),id,f?.Name??FarmName,sales.Count,costs.Count,
            costs.Sum(e=>e.Remaining),agreement,empty||known);
        return new(plan,sales,costs);
    }

    public async Task<Plan> PreviewAsync(MobileDb db,AppSession session,long? farmId=null)
    {
        Plan? result=null;
        await db.ReadSnapshotAsync(c=>result=Inspect(c,session,farmId).Summary);
        return result!;
    }

    public Task ApplyAsync(MobileDb db,AppSession session,Plan expected)
    {
        if(expected.Complete)return Task.CompletedTask;
        return db.ImportRecordsAsync(session,c=>
        {
            var pending=Inspect(c,session,expected.FarmId);
            Require(pending.Summary==expected,"تغيّرت البيانات. أعد معاينة النقل.");
            long id=expected.FarmId;
            if(id==0)
            {
                var farm=new Farm{Name=FarmName,Notes=$"نقل فواتير وتربية {Year} من التقارير. راجع الملكية وتاريخ الاتفاق."};
                c.Insert(farm);id=farm.Id;
            }
            void Audit(string entity,long number,string reference)
            {
                c.Insert(new AuditLog{UserId=session.CurrentUser!.Id,UserName=session.CurrentUser.FullName,
                    Action="جلب من التقارير",EntityName=entity,EntityId=number.ToString(),
                    NewValues=JsonSerializer.Serialize(new {Reference=reference,FarmId=id,Transfer=Digest})});
            }
            foreach(var sale in pending.Sales.OrderBy(x=>x.Day))InsertSale(c,id,sale,Audit);
            foreach(var cost in pending.Costs.OrderBy(x=>x.Day))InsertCost(c,id,cost,Audit);
            Require(batch.Sales.All(s=>HasSale(c,id,s))&&batch.Expenses.All(e=>HasExpense(c,id,e)),"تعذرت المطابقة بعد النقل.");
            if(c.Find<FarmSettlementPolicy>(id) is { } policy)
            {
                var lines=FarmSettlement.Calculate(c.Table<SalesInvoice>().Where(i=>i.FarmId==id).ToList(),
                    c.Table<CultivationExpense>().Where(e=>e.FarmId==id).ToList(),policy);
                var account=PartnerSettlement.Calculate(lines,c.Table<FarmPartnerMovement>().Where(m=>m.FarmId==id).ToList(),policy);
                Require(!account.GroupBy(e=>e.Day).Any(day=>day.Any(e=>e.Movement?.Kind=="payout")&&day.Last().Balance<0),
                    "ستتجاوز دفعة سابقة رصيد الشريك. راجع التصفية قبل الاستيراد.");
            }
        });
    }

    private static long Category<T>(SQLiteConnection c,string name,Func<T> create) where T:LocalEntity,new()
    {
        var existing=c.Query<T>("SELECT * FROM \""+c.GetMapping<T>().TableName+"\" WHERE Name=?",name);
        if(existing.Count==0){var row=create();c.Insert(row);return row.Id;}
        var x=existing.Single();
        Require(!x.IsDeleted&&x switch{QatType q=>q.IsActive,DailyExpenseType d=>d.IsActive,
            CultivationExpenseType t=>t.IsActive,_=>false},"نوع موقوف أو محذوف. راجع "+name);
        return x.Id;
    }

    private void InsertSale(SQLiteConnection c,long id,Sale s,Action<string,long,string> audit)
    {
        long? customer=null;
        if(!string.IsNullOrWhiteSpace(s.Buyer))
        {
            var options=c.Table<Customer>().ToList().Where(x=>Normal(x.Name)==Normal(s.Buyer)||
                !string.IsNullOrWhiteSpace(s.Phone)&&x.Phone==s.Phone).ToList();
            if(options.Count==0)
            {
                var buyer=new Customer{Name=s.Buyer,Phone=s.Phone};c.Insert(buyer);customer=buyer.Id;
            }
            else if(options.Count==1&&options[0].IsActive&&!options[0].IsDeleted&&
                Normal(options[0].Name)==Normal(s.Buyer)&&options[0].Phone==s.Phone)customer=options[0].Id;
        }
        var row=new SalesInvoice{InvoiceNumber=s.Num,FarmId=id,InvoiceDate=s.Day,CustomerId=customer,
            BuyerName=s.Buyer,BuyerPhone=s.Phone,GrossAmount=s.Gross,ZakatPercent=5,ZakatAmount=s.Zakat,
            ZakatStatus=s.PaidDate!=null?ZakatPaymentStatus.Paid:s.Zakat==0?ZakatPaymentStatus.NotApplicable:ZakatPaymentStatus.Pending,
            ZakatPaidAt=s.PaidDate,ZakatPaymentReference=s.Ref,TotalExpenses=s.Expenses,NetAmount=s.Net,
            AmountPaid=s.Gross,PaymentStatus=PaymentStatus.Paid,PaymentMethod=PaymentMethod.Cash,Status=InvoiceStatus.Posted,
            Notes=$"من تقرير فواتير {FarmName} {Year}، صفحة {s.Page}"};
        c.Insert(row);
        foreach(var i in s.Items)c.Insert(new SalesInvoiceItem{InvoiceId=row.Id,
            QatTypeId=Category(c,i.Name,()=>new QatType{Name=i.Name}),Quantity=i.Qty,UnitPrice=i.Price,TotalPrice=i.Qty*i.Price});
        foreach(var e in s.Costs)c.Insert(new InvoiceExpense{InvoiceId=row.Id,
            ExpenseTypeId=Category(c,e.Name,()=>new DailyExpenseType{Name=e.Name}),Amount=e.Amount,Notes=e.Note});
        audit(nameof(SalesInvoice),row.Id,s.Num);
    }

    private static void InsertCost(SQLiteConnection c,long id,Expense e,Action<string,long,string> audit)
    {
        long? creditor=null;
        if(e.Creditor!=null)
        {
            var options=c.Table<Creditor>().ToList().Where(x=>Normal(x.Name)==Normal(e.Creditor)).ToList();
            Require(options.Count==0||options.Count==1&&options[0].IsActive&&!options[0].IsDeleted,
                "توجد حسابات متشابهة أو موقوفة للدائن. راجع "+e.Creditor);
            var contact=options.FirstOrDefault()??new Creditor{Name=e.Creditor};
            if(contact.Id==0)c.Insert(contact);
            creditor=contact.Id;
        }
        var row=new CultivationExpense{FarmId=id,
            ExpenseTypeId=Category(c,e.Kind,()=>new CultivationExpenseType{Name=e.Kind}),ExpenseDate=e.Day,
            ReceiptNumber=e.Ref,Notes=e.Note,Amount=e.Amount,PaidAmount=e.Paid,CreditorId=creditor,DueDate=e.Due,
            DebtStatus=creditor==null?CultivationDebtStatus.NoDebt:e.Paid==0?CultivationDebtStatus.Unpaid:CultivationDebtStatus.Partial,
            PaymentType=creditor==null?CultivationExpensePaymentType.Cash:e.Paid==0?CultivationExpensePaymentType.Credit:CultivationExpensePaymentType.Partial};
        c.Insert(row);audit(nameof(CultivationExpense),row.Id,e.Ref);
    }
}
