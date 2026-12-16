using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;

internal static class DashboardChecks
{
    static void Check(bool ok,string label)
    {
        if(!ok)throw new Exception("Dashboard regression: "+label);
    }

    public static async Task RunAsync()
    {
        var original=FileSystem.AppDataDirectory;
        FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(original,"dashboard")).FullName;
        try
        {
            var store=new MobileDb();
            var session=new AppSession(store);
            var service=new QatFarmService(store,session);
            await session.RegisterOwnerAsync("مدير","dashboard@example.test","fixture-only");
            Check((await session.LoginAsync("dashboard@example.test","fixture-only")).Success,"owner login");
            var a=new Farm{Name="ألف"};
            var b=new Farm{Name="باء"};
            var c=new Farm{Name="جيم"};
            await service.SaveFarmAsync(c,FarmOwnership.Private(DateTime.Today));
            var day=DateTime.Today;
            await service.SaveFarmAsync(a,new(){StartDate=day.AddYears(-1),OwnerPercent=50,ShareOfPartnerPercent=50,OpeningLoss=200});
            await service.SaveFarmAsync(b,new(){StartDate=day,OwnerPercent=20,ShareOfPartnerPercent=25});
            await service.SaveCultivationExpenseAsync(new(){FarmId=a.Id,ExpenseDate=day,ExpenseTypeId=1,Amount=100});
            int notices=0;
            store.Committed+=()=>notices++;
            try{await store.WriteAsync(db=>throw new InvalidDataException("rollback"));}
            catch(InvalidDataException){}
            Check(notices==0,"failed write notified");
            Task<long> Sale(Farm f,decimal price,decimal rate,DateTime date)=>service.SaveInvoiceAsync(new(){
                FarmId=f.Id,InvoiceDate=date,Items=[new(){QatTypeId=1,Quantity=1,UnitPrice=price}],
                ZakatPercent=rate,AmountPaid=price
            });
            var id=await service.SaveInvoiceAsync(new(){FarmId=a.Id,InvoiceDate=day,
                Items=[new(){QatTypeId=1,Quantity=2,UnitPrice=350},new(){QatTypeId=2,Quantity=3,UnitPrice=100}],
                Expenses=[new(){ExpenseTypeId=1,Amount=50}],AmountPaid=1000,ZakatPercent=5});
            Check(notices==1,"sale not delivered once");
            var first=(await service.GetDashboardAsync()).Shares.Single(f=>f.FarmId==a.Id);
            Check(first.PrivateRight==300 && first.HalfRight==150 && first.OwnerRight==450 &&
                first.Recovered==300 && first.PartnerRight==150 && first.PendingZakat==50,"split after recovery");
            await Sale(b,100,0,day);
            var historic=await Sale(b,300,0,day);
            // Reproduce legacy records predating an agreement or missing one altogether.
            var legacy=await store.GetAsync();
            await legacy.ExecuteAsync("UPDATE SalesInvoices SET InvoiceDate=? WHERE Id=?",day.AddDays(-1),historic);
            await Sale(c,200,5,day); // zakat still applies without a settlement policy
            await legacy.ExecuteAsync("DELETE FROM FarmSettlementPolicies WHERE FarmId=?",c.Id);
            var cancelled=await Sale(a,100,5,day);
            await service.CancelInvoiceAsync(cancelled);
            await service.SavePartnerMovementAsync(new(){FarmId=a.Id,Day=day,Kind="advance",Amount=50,
                FundingSource="cash",FundingAccount="cash",Reference="D-1",Memo="سلفة"});
            var d=await service.GetDashboardAsync();
            var total=DashboardShares.Total(d.Shares);
            Check(total.Agreements==2 && d.Shares.Single(f=>f.FarmId==c.Id).Agreements==0,"no default split");
            Check(total.OwnerRight==490 && total.PartnerRight==210 && total.Distributable==700 &&
                total.PartnerBalance==160 && total.PendingZakat==60 && total.PendingZakat==d.PendingZakat,
                "independent farms and current account");
            var report=await service.GetAnalyticalReportDataAsync(a.Id,day.AddYears(-1),day);
            Check(report.Rows.Sum(x=>x.PrivateRight+x.HalfRight)==first.OwnerRight && report.PartnerClosing==100,"report agrees");
            var gl=GeneralJournal.Read((await store.GetAsync()).GetConnection(),day.AddYears(-2),day);
            Check(gl.Balances.Single(x=>x.Code=="203").EndCr==100*total.PartnerBalance,"ledger agrees");
            await service.ConfirmZakatPaidAsync(id,"Z-1");
            Check(DashboardShares.Total((await service.GetDashboardAsync()).Shares)==total with{PendingZakat=10},"zakat payment changed split");
            await store.CheckAsync();
            var db=await store.GetAsync();
            var employee=session.CurrentUser!;
            employee.Role=UserRole.Employee;
            await db.UpdateAsync(employee);
            Check((await service.GetDashboardAsync()).Shares.Count==0,"employee received private amounts");
            Console.WriteLine("PASS dashboard after sale, loss recovery, two agreements, missing policy, cancellation, 203, zakat, permissions, commit and rollback");
        }
        finally{FileSystem.AppDataDirectory=original;}
    }
}
