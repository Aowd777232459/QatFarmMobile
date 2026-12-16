using Microsoft.Maui.Storage;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;
using SQLite;

internal static class FarmOwnershipChecks
{
    static void Check(bool ok, string message)
    {
        if(!ok)throw new Exception("Ownership: "+message);
    }
    static async Task Reject(Func<Task> operation)
    {
        try{await operation();}catch(InvalidOperationException){return;}
        throw new Exception("Expected an ownership validation failure");
    }

    public static async Task RunAsync()
    {
        var original=FileSystem.AppDataDirectory;
        FileSystem.AppDataDirectory=Directory.CreateDirectory(Path.Combine(original,"ownership")).FullName;
        try
        {
            var store=new MobileDb();
            var session=new AppSession(store);
            var service=new QatFarmService(store,session);
            await session.RegisterOwnerAsync("مدير","split@example.test","test-only");
            Check((await session.LoginAsync("split@example.test","test-only")).Success,"login");
            var db=await store.GetAsync();
            var day=DateTime.Today;
            var solo=new Farm{Name="فردية"};
            var shared=new Farm{Name="مشتركة"};
            foreach(var bad in new decimal[]{-1,0,100,101,30.001m})
                await Reject(()=>service.SaveFarmAsync(shared,FarmOwnership.Shared(day,bad)));
            await Reject(()=>service.SaveFarmAsync(shared));
            await Reject(()=>service.SaveFarmAsync(shared,FarmOwnership.Shared(day.AddDays(1),30)));
            await Reject(()=>service.SaveFarmAsync(shared,FarmOwnership.Private(day,-1)));
            Check(shared.Id==0 && !((await service.GetFarmsAsync()).Any()),"invalid creation rolled back");
            var audits=await db.Table<AuditLog>().CountAsync();
            await db.ExecuteAsync("CREATE TRIGGER failpolicy BEFORE INSERT ON FarmSettlementPolicies BEGIN SELECT RAISE(ABORT,'interrupted'); END");
            try{await service.SaveFarmAsync(shared,FarmOwnership.Shared(day,30));throw new Exception("trigger failed");}
            catch(SQLiteException){}
            await db.ExecuteAsync("DROP TRIGGER failpolicy");
            Check(shared.Id==0 && (await service.GetFarmsAsync()).Count==0 && (await db.Table<AuditLog>().CountAsync())==audits,"atomic retry");
            await service.SaveFarmAsync(solo,FarmOwnership.Private(day));
            Check(FarmSettlement.TryReadAmount("٣٠٫٢٥",out var rate) && rate==30.25m,"Arabic rate");
            await service.SaveFarmAsync(shared,FarmOwnership.Shared(day,rate,50));
            await Reject(()=>service.SaveFarmAsync(shared,FarmOwnership.Private(day)));
            await Reject(()=>service.SaveSettlementPolicyAsync(new(){FarmId=shared.Id,OwnerPercent=20,StartDate=day}));
            shared.Name="مشتركة بعد التعديل";
            await service.SaveFarmAsync(shared);
            var policies=await service.GetFarmPoliciesAsync();
            Check(policies[shared.Id].OwnerPercent==69.75m && policies[shared.Id].ShareOfPartnerPercent==0,"agreement after rename");
            InvoiceEditorModel Sale(long id)=>new(){FarmId=id,InvoiceDate=day,AmountPaid=1000,ZakatPercent=5,
                Items=[new(){QatTypeId=1,Quantity=2,UnitPrice=350},new(){QatTypeId=2,Quantity=3,UnitPrice=100}],
                Expenses=[new(){ExpenseTypeId=1,Amount=50}]};
            var oldSale=Sale(shared.Id);oldSale.InvoiceDate=day.AddDays(-1);
            await Reject(()=>service.SaveInvoiceAsync(oldSale));
            await service.SaveInvoiceAsync(Sale(solo.Id));
            var sale=Sale(shared.Id);
            var stale=await service.GetSaleBasisAsync(shared.Id,0,day);
            await service.SaveCultivationExpenseAsync(new(){FarmId=shared.Id,ExpenseDate=day,ExpenseTypeId=1,Amount=50});
            await Reject(()=>service.SaveInvoiceAsync(sale,stale));
            var basis=(await service.GetSaleBasisAsync(shared.Id,0,day))!;
            var preview=basis.Preview(sale);
            Check(preview.Recovery==100 && preview.PrivateRight==558 && preview.HalfRight==0 && preview.PartnerRight==242,"net sale preview");
            var saved=await service.SaveInvoiceAsync(sale,basis);
            var list=await service.GetInvoicesAsync(null,day.Year);
            var posted=list.Single(x=>x.Invoice.Id==saved).Split!;
            Check(posted.PrivateRight==558 && posted.PartnerRight==242 && posted.Distributable==800,"posted split");
            var privateSale=list.Single(x=>x.Invoice.FarmId==solo.Id).Split!;
            Check(privateSale.PrivateRight==900 && privateSale.PartnerRight==0,"sole owner");
            var ledger=GeneralJournal.Read(db.GetConnection(),day,day);
            Check(ledger.Balances.Single(b=>b.Code=="203").EndCr==24200,"ledger");
            var next=await service.GetSaleBasisAsync(shared.Id,0,day);
            Check(next!.Opening==0 && (await service.GetSaleBasisAsync(shared.Id,saved,day))!.Opening==100,"same day edit and next");
            await service.CancelInvoiceAsync(saved);
            Check((await service.GetSaleBasisAsync(shared.Id,0,day))!.Opening==100,"cancel");
            var legacy=new Farm{Name="قديمة"};
            await db.InsertAsync(legacy);
            await Reject(()=>service.SaveInvoiceAsync(Sale(legacy.Id)));
            await service.SaveSettlementPolicyAsync(new(){FarmId=legacy.Id,StartDate=day,OwnerPercent=50,ShareOfPartnerPercent=50});
            await service.SaveInvoiceAsync(Sale(legacy.Id));
            var line=(await service.GetInvoicesAsync(legacy.Id,day.Year)).Single().Split!;
            Check(line.PrivateRight==450 && line.HalfRight==225 && line.PartnerRight==225,"legacy two-step");
            await store.CheckAsync();
            var employee=session.CurrentUser!;
            employee.Role=UserRole.Employee;
            await db.UpdateAsync(employee);
            await Reject(()=>service.SaveFarmAsync(new(){Name="غير مصرّح"},FarmOwnership.Private(day)));
            Check((await service.GetFarmPoliciesAsync()).Count==0 && (await service.GetInvoicesAsync(null,day.Year)).All(x=>x.Split==null),"permissions");
            Console.WriteLine("PASS private, direct, fractional and advanced shares, preview, stale data, cancellation, ledger, rollback and roles");
        }
        finally{FileSystem.AppDataDirectory=original;}
    }
}
