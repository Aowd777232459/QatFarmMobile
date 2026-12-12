using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

internal static class AccountingSafety
{
    private static void Check(bool condition,string message)
    {
        if(!condition) throw new Exception("Accounting regression: "+message);
    }

    private sealed record Counts(int Farms,int Customers,int Invoices,int Items,int Costs,
        int Movements,int Vouchers,int Policies,int Receipts,int Audits,int Users);

    private static async Task<Counts> CountAsync(MobileDb store)
    {
        Counts? result=null;
        await store.ReadSnapshotAsync(c=>result=new(c.Table<Farm>().Count(),c.Table<Customer>().Count(),
            c.Table<SalesInvoice>().Count(),c.Table<SalesInvoiceItem>().Count(),c.Table<CultivationExpense>().Count(),
            c.Table<FarmPartnerMovement>().Count(),c.Table<LedgerVoucher>().Count(),c.Table<FarmSettlementPolicy>().Count(),
            c.Table<CustomerPayment>().Count(),c.Table<AuditLog>().Count(),c.Table<AppUser>().Count()));
        return result!;
    }

    private static async Task RejectAsync(MobileDb store,Func<Task> write,string expectedMessage)
    {
        var before=await CountAsync(store);
        var rejected=false;
        try {await write();}
        catch(InvalidOperationException ex)
        {
            Check(ex.Message.Contains(expectedMessage,StringComparison.Ordinal),
                $"wrong rejection: expected '{expectedMessage}', received '{ex.Message}'");
            rejected=true;
        }
        Check(rejected,"invalid transaction was accepted: "+expectedMessage);
        Check(before==await CountAsync(store),"rejected transaction left records or an audit entry");
    }

    private static InvoiceEditorModel Invoice(long farm,long customer,DateTime date,decimal gross,decimal paid) => new()
    {
        FarmId=farm,CustomerId=customer,InvoiceDate=date,AmountPaid=paid,
        PaymentMethod=paid==0?PaymentMethod.Credit:PaymentMethod.Cash,ZakatPercent=0,
        Items=[new(){QatTypeId=1,Quantity=1,UnitPrice=gross}]
    };

    private static FarmPartnerMovement Movement(long farm,DateTime date,string kind,decimal amount,string reference) => new()
    {
        FarmId=farm,Day=date,Kind=kind,Amount=amount,Reference=reference,
        Memo="سند اختبار محاسبي",FundingSource="تمويل الاختبار",
        FundingAccount=kind is "payout" or "advance" or "repayment" or "obligation"?"cash":""
    };

    public static async Task RunAsync()
    {
        var originalDirectory=FileSystem.AppDataDirectory;
        FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"awad-accounting-"+Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var store=new MobileDb();
            var session=new AppSession(store);
            var service=new QatFarmService(store,session);
            await session.RegisterOwnerAsync("مالك الاختبار","safety-owner@test.local","password123");
            await RejectAsync(store,()=>service.SaveFarmAsync(new(){Name="غير مصرح"}),"سجّل الدخول");
            Check((await session.LoginAsync("safety-owner@test.local","password123")).Success,"owner login failed");

            await service.SaveUserAsync(new(){FullName="مدير ثان",Email="second@test.local",Password="password123",Role=UserRole.Administrator});
            var second=(await service.GetUsersAsync()).Single(x=>x.Email=="second@test.local");
            var secondSession=new AppSession(store);
            var secondService=new QatFarmService(store,secondSession);
            Check((await secondSession.LoginAsync(second.Email,"password123")).Success,"second administrator login");
            await service.SaveUserAsync(new(){Id=second.Id,FullName=second.FullName,Email=second.Email,Role=UserRole.Accountant});
            await RejectAsync(store,()=>secondService.SaveFarmAsync(new(){Name="صلاحية قديمة"}),"تغيّر الحساب");
            Check((await secondSession.LoginAsync(second.Email,"password123")).Success,"accountant relogin");
            await service.SaveUserAsync(new(){Id=second.Id,FullName=second.FullName,Email=second.Email,Role=UserRole.Accountant,IsActive=false});
            await RejectAsync(store,()=>secondService.SaveCustomerAsync(new(){Name="حساب موقوف"}),"تغيّر الحساب");
            await service.SaveUserAsync(new(){Id=second.Id,FullName=second.FullName,Email=second.Email,Role=UserRole.Accountant,IsActive=true});
            Check((await secondSession.LoginAsync(second.Email,"password123")).Success,"reactivated login");
            await service.SaveUserAsync(new(){Id=second.Id,FullName=second.FullName,Email=second.Email,Role=UserRole.Accountant,Password="replacement123"});
            await RejectAsync(store,()=>secondService.SaveCreditorAsync(new(){Name="جلسة قبل تغيير كلمة المرور"}),"تغيّر الحساب");
            Check(!(await secondSession.LoginAsync(second.Email,"password123")).Success && !secondSession.IsAuthenticated,"failed login retained old identity");
            await RejectAsync(store,()=>secondService.SaveFarmAsync(new(){Name="جلسة فاشلة"}),"سجّل الدخول");
            await RejectAsync(store,()=>service.SaveUserAsync(new(){FullName="غير صالح",Email="invalid@test.local",Password="password123",Role=(UserRole)99}),"دور المستخدم");
            Console.WriteLine("PASS unauthenticated, disabled, role-changed and password-reset session writes rejected atomically");

            var farm=new Farm{Name="فحص المستحقات"};
            var customer=new Customer{Name="عميل الاختبار"};
            await service.SaveFarmAsync(farm);
            await service.SaveCustomerAsync(customer);
            var start=DateTime.Today.AddDays(-10);
            var policy=new FarmSettlementPolicy{FarmId=farm.Id,StartDate=start,OpeningLoss=100,OwnerPercent=0,ShareOfPartnerPercent=0};
            await service.SaveSettlementPolicyAsync(policy);
            await RejectAsync(store,()=>service.SaveSettlementPolicyAsync(policy),"معتمد مسبقًا");

            await RejectAsync(store,()=>service.SaveCustomerAsync(new(){Name="خارج النطاق",OpeningBalance=decimal.MinValue}),"الرصيد وحد الائتمان");
            var impossible=Invoice(farm.Id,customer.Id,DateTime.Today,decimal.MaxValue,0);
            impossible.Items[0].Quantity=2;
            await RejectAsync(store,()=>service.SaveInvoiceAsync(impossible),"صنفًا");
            await RejectAsync(store,()=>service.SaveInvoiceAsync(Invoice(farm.Id,customer.Id,DateTime.Today.AddDays(1),100,0)),"التواريخ");
            await RejectAsync(store,()=>service.SaveCultivationExpenseAsync(new(){FarmId=farm.Id,ExpenseTypeId=1,Amount=10,ExpenseDate=DateTime.Today.AddDays(1)}),"مستقبلي");
            await RejectAsync(store,()=>service.SaveCultivationExpenseAsync(new(){FarmId=farm.Id,ExpenseTypeId=1,Amount=10,ExpenseDate=DateTime.Today,PaymentType=(CultivationExpensePaymentType)99}),"طريقة السداد");
            await RejectAsync(store,()=>service.SavePartnerMovementAsync(Movement(farm.Id,DateTime.Today.AddDays(1),"advance",1,"FUTURE")),"التاريخ");
            await RejectAsync(store,()=>service.SaveVoucherAsync(new(){Day=DateTime.Today.Ticks,Debit="110",Credit="401",Cents=100,Memo="محاولة تجاوز حساب مراقبة"}),"حسابين");
            await RejectAsync(store,()=>service.SaveVoucherAsync(new(){Day=DateTime.Today.AddDays(1).Ticks,Debit="101",Credit="301",Cents=100,Memo="تاريخ لاحق"}),"مستقبلي");
            var voucherId=await service.SaveVoucherAsync(new(){Day=DateTime.Today.Ticks,Debit="102",Credit="301",Cents=50000,Memo="تمويل البنك"});
            await RejectAsync(store,()=>service.SaveVoucherAsync(new(){Id=voucherId,Day=DateTime.Today.Ticks,Debit="102",Credit="301",Cents=90000,Memo="استبدال"}),"مرحّل بالفعل");
            var db=await store.GetAsync();
            Check((await db.FindAsync<LedgerVoucher>(voucherId)).Cents==50000,"duplicate voucher overwrote the committed amount");
            Check(await db.Table<AuditLog>().Where(a=>a.EntityId==voucherId).CountAsync()==1,"voucher audit missing or duplicated");
            Console.WriteLine("PASS document date/amount/enumeration guards, control accounts and immutable voucher identifiers");

            await service.SaveInvoiceAsync(Invoice(farm.Id,customer.Id,start.AddDays(1),50,50));
            await RejectAsync(store,()=>service.SavePartnerMovementAsync(Movement(farm.Id,start.AddDays(1),"payout",1,"LOSS")),"يتجاوز رصيد الشريك");
            await service.SaveInvoiceAsync(Invoice(farm.Id,customer.Id,start.AddDays(2),150,150));
            var beforePayout=await CountAsync(store);
            var laterId=await service.SavePartnerMovementAsync(Movement(farm.Id,start.AddDays(4),"payout",60,"PAYOUT-LATER"));
            var afterPayout=await CountAsync(store);
            Check(afterPayout.Movements==beforePayout.Movements+1 && afterPayout.Audits==beforePayout.Audits+1,"payout and audit were not committed together");
            Check((await db.FindAsync<FarmPartnerMovement>(laterId)).UserId==session.CurrentUser!.Id,"payout actor was not recorded");
            await RejectAsync(store,()=>service.SavePartnerMovementAsync(Movement(farm.Id,start.AddDays(4),"advance",1," payout-later ")),"مستخدم من قبل");
            await RejectAsync(store,()=>service.SavePartnerMovementAsync(Movement(farm.Id,start.AddDays(2),"payout",50,"BACKDATED-OVER")),"دفعة لاحقة");
            await service.SavePartnerMovementAsync(Movement(farm.Id,start.AddDays(2),"payout",40,"BACKDATED-EXACT"));
            var afterFullDistribution=await service.GetAnnualFinanceSummaryAsync(farm.Id,DateTime.Today.Year);
            // All profit belongs to the partner in this fixture. Cash left from the
            // recovery of opening losses is not a second batch of distributable profit.
            Check(afterFullDistribution.SafeDistributableProfit==0,"already distributed profit was recreated from recovered-loss cash");
            await service.SavePartnerMovementAsync(Movement(farm.Id,start.AddDays(5),"advance",5,"EXPLICIT-DEBT"));
            await RejectAsync(store,()=>service.SavePartnerMovementAsync(Movement(farm.Id,DateTime.Today,"payout",1,"AFTER-ADVANCE")),"يتجاوز رصيد الشريك");

            var openingFarm=new Farm{Name="افتتاح الشريك"};
            await service.SaveFarmAsync(openingFarm);
            await service.SaveSettlementPolicyAsync(new(){FarmId=openingFarm.Id,StartDate=start,OwnerPercent=50,ShareOfPartnerPercent=50});
            await RejectAsync(store,()=>service.SavePartnerMovementAsync(Movement(openingFarm.Id,start.AddDays(1),"opening-credit",20,"OPENING-WRONG-DATE")),"مرة واحدة");
            await service.SavePartnerMovementAsync(Movement(openingFarm.Id,start,"opening-credit",20,"OPENING"));
            await RejectAsync(store,()=>service.SavePartnerMovementAsync(Movement(openingFarm.Id,start,"opening-debt",10,"SECOND-OPENING")),"مرة واحدة");
            Console.WriteLine("PASS loss recovery before payout, exact entitlement, backdated payout protection, duplicate reference and opening rules");

            var historicalYear=DateTime.Today.Year-2;
            var historicalStart=new DateTime(historicalYear,1,1);
            var annualFarm=new Farm{Name="فحص التقرير السنوي"};
            await service.SaveFarmAsync(annualFarm);
            await service.SaveSettlementPolicyAsync(new(){FarmId=annualFarm.Id,StartDate=historicalStart,OpeningLoss=100,OwnerPercent=50,ShareOfPartnerPercent=50});
            await service.SaveCultivationExpenseAsync(new(){FarmId=annualFarm.Id,ExpenseTypeId=1,ExpenseDate=historicalStart,Amount=200});
            var annualInvoice=Invoice(annualFarm.Id,customer.Id,historicalStart.AddDays(1),1000,700);
            annualInvoice.ZakatPercent=5;
            annualInvoice.Expenses=[new(){ExpenseTypeId=1,Amount=50}];
            var annualId=await service.SaveInvoiceAsync(annualInvoice);
            var beforeCollection=await service.GetAnnualFinanceSummaryAsync(annualFarm.Id,historicalYear);
            Check(beforeCollection.SafeDistributableProfit==400 && beforeCollection.CollectedSales==700 && beforeCollection.CollectedDuringYear==700,"independent annual cash/profit calculation");
            await service.AddCustomerPaymentAsync(customer.Id,annualId,300,PaymentMethod.Cash,"LATER-YEAR");
            var afterCollection=await service.GetAnnualFinanceSummaryAsync(annualFarm.Id,historicalYear);
            Check(afterCollection.SafeDistributableProfit==400 && afterCollection.CollectedSales==1000 && afterCollection.CollectedDuringYear==700,
                "later-year receipt changed prior-year distribution or was counted twice");
            await service.SavePartnerMovementAsync(Movement(annualFarm.Id,historicalStart.AddDays(2),"payout",100,"HISTORIC-PAYOUT"));
            Check((await service.GetAnnualFinanceSummaryAsync(annualFarm.Id,historicalYear)).SafeDistributableProfit==300,"paid partner distribution did not reduce available cash");
            await service.SaveVoucherAsync(new(){Day=historicalStart.AddDays(3).Ticks,Debit="302",Credit="101",Cents=50000,Memo="مسحوبات مسجلة في الفترة"});
            Check((await service.GetAnnualFinanceSummaryAsync(annualFarm.Id,historicalYear)).SafeDistributableProfit==0,"distribution exceeded real recorded cash/bank after liabilities");

            var document=await service.GetInvoiceReportDataAsync(annualId);
            Check(document.Items.Sum(i=>i.TotalPrice)==document.Invoice.GrossAmount && document.Expenses.Sum(e=>e.Amount)==document.Invoice.TotalExpenses &&
                document.Receipts.Sum(p=>p.Amount)==300 && document.Invoice.AmountPaid-document.Receipts.Sum(p=>p.Amount)==700,"single-invoice report receipt/detail mismatch");
            var annualReport=await service.GetAnnualReportDataAsync(annualFarm.Id,historicalYear);
            Check(annualReport.Invoices.Count==1 && annualReport.Summary.GrossSales==1000 &&
                annualReport.Invoices.Sum(d=>d.Items.Sum(i=>i.TotalPrice))==1000 && annualReport.CultivationRows.Sum(c=>c.Expense.Amount)==200 &&
                annualReport.Summary.CollectedSales==annualReport.Invoices.Sum(i=>i.Invoice.AmountPaid),"annual report graph and summary disagree");
            // Interleave real writes and report exports. Each detached report must
            // describe one complete commit, regardless of which task acquired the gate.
            var writers=Enumerable.Range(0,8).Select(i=>service.SaveInvoiceAsync(Invoice(annualFarm.Id,customer.Id,historicalStart.AddDays(4+i),10+i,10+i))).ToArray();
            var reports=Enumerable.Range(0,8).Select(_=>service.GetAnnualReportDataAsync(annualFarm.Id,historicalYear)).ToArray();
            await Task.WhenAll(writers.Cast<Task>().Concat(reports));
            foreach(var report in await Task.WhenAll(reports))
                Check(report.Summary.GrossSales==report.Invoices.Where(i=>i.Invoice.Status==InvoiceStatus.Posted).Sum(i=>i.Invoice.GrossAmount) &&
                    report.Invoices.All(i=>i.Invoice.GrossAmount==i.Items.Sum(item=>item.TotalPrice)),"report mixed invoice headers/details from different commits");
            Check(annualReport.Invoices.Count==1 && annualReport.Summary.GrossSales==1000,"detached report mutated after another write");
            var analytical=await service.GetAnalyticalReportDataAsync(annualFarm.Id,historicalStart,historicalStart.AddYears(1).AddDays(-1));
            Check(analytical.Rows.Count==9 && analytical.Invoices.Count==9 && analytical.Opening==100 && analytical.NewLoss==200 && analytical.Closing==0 &&
                analytical.Rows.Sum(r=>r.Recovery)==300 && analytical.Rows.Sum(r=>r.Distributable)==708 && analytical.PartnerClosing==77 &&
                analytical.Collections.Total==808,"analytical snapshot lost recovery, collections or partner movements");
            Check(analytical.Rows.All(r=>analytical.Invoices[r.Invoice.Id].Items.Sum(i=>i.TotalPrice)==r.Invoice.GrossAmount),"analytical documents disagree with settlement rows");
            // The selected invoice's persisted date controls a fresh single report;
            // stale date arguments from an older screen must not exclude its history.
            var single=await service.GetAnalyticalReportDataAsync(annualFarm.Id,DateTime.Today,DateTime.Today,annualId);
            Check(single.Single && single.From==historicalStart.AddDays(1) && single.To==single.From && single.Rows.Single().Invoice.Id==annualId &&
                single.Opening==300 && single.Rows.Single().Recovery==300 && single.PartnerOpening==0 && single.PartnerClosing==150 && single.Invoices.Count==1,
                "fresh single-invoice settlement lost its preceding losses or partner context");
            await store.CheckAsync();
            Console.WriteLine("PASS annual date cutoff, payout/cash ceilings and complete invoice/annual/analytical snapshots under writes");
        }
        finally {FileSystem.AppDataDirectory=originalDirectory;}
    }
}
