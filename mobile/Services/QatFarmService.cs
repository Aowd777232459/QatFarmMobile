using System.Text.Json;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Models;
using SQLite;

namespace QatFarm.Mobile.Services;

public sealed class QatFarmService
{
    private readonly MobileDb _db;
    private readonly AppSession _session;

    public QatFarmService(MobileDb db, AppSession session)
    {
        _db = db;
        _session = session;
    }

    private async Task<SQLiteAsyncConnection> DbAsync() => await _db.GetAsync();

    private static bool ValidMoney(decimal amount) => amount>=0 && amount<=Ledger.MaximumAmount && decimal.Round(amount,2)==amount;
    private static bool ValidDate(DateTime day) => day.Date>DateTime.MinValue.Date && day.Date<=DateTime.Today;

    // Recheck the account inside the same gated transaction as the write. An open page
    // must not keep the permissions of a user that another administrator disabled,
    // or of a different account restored into the same numeric user ID.
    private Task WriteAsync(Action<SQLiteConnection> action) => _db.WriteAsync(db =>
    {
        RequireCurrentUser(db);
        action(db);
    });

    private void RequireCurrentUser(SQLiteConnection db)
    {
        var user = _session.CurrentUser ?? throw new InvalidOperationException("سجّل الدخول قبل حفظ البيانات.");
        var current = db.Find<AppUser>(user.Id);
        if (current is null || current.IsDeleted || !current.IsActive || current.Role!=user.Role ||
            current.Email!=user.Email || current.PasswordHash!=user.PasswordHash || current.PasswordSalt!=user.PasswordSalt)
            throw new InvalidOperationException("تغيّر الحساب أو صلاحياته. سجّل الدخول من جديد.");
    }
    private static void CheckPayment(decimal amount,PaymentMethod method)
    {
        if(amount<=0 || !ValidMoney(amount) || method is not (PaymentMethod.Cash or PaymentMethod.Transfer))
            throw new InvalidOperationException("اختر الصندوق أو البنك وأدخل دفعة صحيحة.");
    }

    private static void CheckEditable(SQLiteConnection db, SalesInvoice invoice)
    {
        if(invoice.IsDeleted || invoice.Status==InvoiceStatus.Cancelled || invoice.ZakatStatus==ZakatPaymentStatus.Paid ||
           db.ExecuteScalar<int>("SELECT COUNT(*) FROM CustomerPayments WHERE SalesInvoiceId=? AND IsDeleted=0",invoice.Id)>0)
            throw new InvalidOperationException("الفاتورة ملغاة أو مرتبطة بسند قبض أو زكاة مسددة. لا يمكن تعديلها أو إلغاؤها.");
    }

    private void EnsureAdmin()
    {
        if (!_session.IsAdmin) throw new InvalidOperationException("هذه العملية متاحة للمدير فقط.");
    }

    private AuditLog Audit(string action, string entity, long id, object? oldValue = null, object? newValue = null)
    {
        return new AuditLog
        {
            UserId = _session.CurrentUser?.Id,
            UserName = _session.CurrentUser?.FullName ?? "النظام",
            Action = action,
            EntityName = entity,
            EntityId = id.ToString(),
            OldValues = oldValue is null ? null : JsonSerializer.Serialize(oldValue),
            NewValues = newValue is null ? null : JsonSerializer.Serialize(newValue),
            ActionDate = DateTime.Now
        };
    }

    public async Task<List<Farm>> GetFarmsAsync(bool activeOnly = false)
    {
        var db = await DbAsync();
        var rows = await db.Table<Farm>().Where(x => !x.IsDeleted).OrderBy(x => x.Name).ToListAsync();
        return activeOnly ? rows.Where(x => x.IsActive).ToList() : rows;
    }

    public async Task<Dictionary<long,FarmSettlementPolicy>> GetFarmPoliciesAsync()
    {
        Dictionary<long,FarmSettlementPolicy> result = [];
        await _db.ReadSnapshotAsync(db =>
        {
            RequireCurrentUser(db);
            if (_session.CanRecordPayments)
                result = db.Table<FarmSettlementPolicy>().ToList().ToDictionary(p=>p.FarmId);
        });
        return result;
    }

    public async Task<SaleBasis?> GetSaleBasisAsync(long farmId,long invoiceId,DateTime date)
    {
        if(farmId<=0 || !_session.CanRecordPayments || !ValidDate(date)) return null;
        SaleBasis? basis=null;
        await _db.ReadSnapshotAsync(db =>
        {
            RequireCurrentUser(db);
            basis=SaleBasis.Read(db,farmId,invoiceId,date);
        });
        return basis;
    }

    public async Task SaveFarmAsync(Farm model, FarmSettlementPolicy? agreement=null)
    {
        if (string.IsNullOrWhiteSpace(model.Name)) throw new InvalidOperationException("اسم المزرعة مطلوب.");
        long insertedId=0;
        await WriteAsync(db =>
        {
            if (model.Id == 0)
            {
                if(agreement is null || agreement.FarmId!=0) throw new InvalidOperationException("اختر ملكية المزرعة قبل الحفظ.");
                // SQLite assigns an id before commit. Keep it off the editor until both inserts succeed.
                var farm=new Farm { Name=model.Name.Trim(), OwnerName=model.OwnerName, Phone=model.Phone,
                    Location=model.Location, Notes=model.Notes, IsActive=model.IsActive, CreatedAt=DateTime.Now };
                db.Insert(farm);
                db.Insert(Audit("إضافة", nameof(Farm), farm.Id, null, farm));
                InsertPolicy(db,new FarmSettlementPolicy { FarmId=farm.Id, StartDate=agreement.StartDate,
                    OwnerPercent=agreement.OwnerPercent, ShareOfPartnerPercent=agreement.ShareOfPartnerPercent,
                    OpeningLoss=agreement.OpeningLoss });
                insertedId=farm.Id;
            }
            else
            {
                EnsureAdmin();
                if(agreement!=null) throw new InvalidOperationException("لا يمكن تغيير الاتفاق من تعديل بيانات المزرعة.");
                var old = db.Find<Farm>(model.Id) ?? throw new InvalidOperationException("المزرعة غير موجودة.");
                if(old.IsDeleted) throw new InvalidOperationException("لا يمكن تعديل مزرعة محذوفة.");
                model.IsDeleted=false;
                model.CreatedAt = old.CreatedAt;
                model.Name=model.Name.Trim();
                model.UpdatedAt = DateTime.Now;
                db.Update(model);
                db.Insert(Audit("تعديل", nameof(Farm), model.Id, old, model));
            }
        });
        if(insertedId>0){model.Id=insertedId;model.Name=model.Name.Trim();}
    }

    public async Task DeleteFarmAsync(long id)
    {
        EnsureAdmin();
        await WriteAsync(db =>
        {
            var item = db.Find<Farm>(id);
            if (item is null) return;
            if(db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM SalesInvoices WHERE FarmId=?1 UNION ALL SELECT 1 FROM CultivationExpenses WHERE FarmId=?1 UNION ALL SELECT 1 FROM FarmSettlementPolicies WHERE FarmId=?1)",id)!=0) throw new InvalidOperationException("لا يمكن حذف سجل مرتبط بحركات مالية.");
            item.IsDeleted = true;
            item.IsActive = false;
            item.UpdatedAt = DateTime.Now;
            db.Update(item);
            db.Insert(Audit("حذف منطقي", nameof(Farm), id, item, null));
        });
    }

    public async Task<List<CustomerBalanceRow>> GetCustomersAsync()
    {
        List<CustomerBalanceRow>? result=null;
        await _db.ReadSnapshotAsync(db =>
        {
            var customers=db.Table<Customer>().Where(x=>!x.IsDeleted).OrderBy(x=>x.Name).ToList();
            var invoices=db.Table<SalesInvoice>().Where(x=>!x.IsDeleted && x.Status==InvoiceStatus.Posted).ToList();
            var payments=db.Table<CustomerPayment>().Where(x=>!x.IsDeleted).ToList();
            result=customers.Select(c=>new CustomerBalanceRow
            {
                Customer=c,
                Invoiced=invoices.Where(i=>i.CustomerId==c.Id).Sum(i=>i.GrossAmount),
                Paid=invoices.Where(i=>i.CustomerId==c.Id).Sum(i=>i.AmountPaid)+
                    payments.Where(p=>p.CustomerId==c.Id && p.SalesInvoiceId is null).Sum(p=>p.Amount)
            }).ToList();
        });
        return result!;
    }

    public async Task<List<Customer>> GetCustomerLookupsAsync()
    {
        var db = await DbAsync();
        return await db.Table<Customer>().Where(x => !x.IsDeleted && x.IsActive).OrderBy(x => x.Name).ToListAsync();
    }

    public async Task SaveCustomerAsync(Customer model)
    {
        if (string.IsNullOrWhiteSpace(model.Name)) throw new InvalidOperationException("اسم العميل مطلوب.");
        if(!_session.CanRecordPayments && model.OpeningBalance!=0)throw new InvalidOperationException("الرصيد الافتتاحي متاح للمدير والمحاسب.");
        if(model.OpeningBalance < -Ledger.MaximumAmount || model.OpeningBalance > Ledger.MaximumAmount ||
           decimal.Round(model.OpeningBalance,2)!=model.OpeningBalance || !ValidMoney(model.CreditLimit))
            throw new InvalidOperationException("راجع الرصيد وحد الائتمان، يسمح بمنزلتين عشريتين.");
        await WriteAsync(db =>
        {
            if (model.Id == 0)
            {
                model.Name = model.Name.Trim();
                model.CreatedAt=DateTime.Now;
                model.IsDeleted=false;
                db.Insert(model);
                db.Insert(Audit("إضافة", nameof(Customer), model.Id, null, model));
            }
            else
            {
                EnsureAdmin();
                var old = db.Find<Customer>(model.Id) ?? throw new InvalidOperationException("العميل غير موجود.");
                if(old.IsDeleted) throw new InvalidOperationException("لا يمكن تعديل عميل محذوف.");
                model.IsDeleted=false;
                model.CreatedAt = old.CreatedAt;
                model.UpdatedAt = DateTime.Now;
                db.Update(model);
                db.Insert(Audit("تعديل", nameof(Customer), model.Id, old, model));
            }
        });
    }

    public async Task DeleteCustomerAsync(long id)
    {
        EnsureAdmin();
        await WriteAsync(db =>
        {
            var item = db.Find<Customer>(id);
            if (item is null) return;
            if(db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM SalesInvoices WHERE CustomerId=?1 UNION ALL SELECT 1 FROM CustomerPayments WHERE CustomerId=?1 UNION ALL SELECT 1 FROM Customers WHERE Id=?1 AND OpeningBalance<>0)",id)!=0) throw new InvalidOperationException("لا يمكن حذف سجل مرتبط بحركات مالية.");
            item.IsDeleted = true;
            item.IsActive = false;
            item.UpdatedAt = DateTime.Now;
            db.Update(item);
            db.Insert(Audit("حذف منطقي", nameof(Customer), id, item, null));
        });
    }

    public async Task<List<CustomerPayment>> InvoiceReceiptsAsync(long id)
    {
        var db=await DbAsync();
        return await db.Table<CustomerPayment>().Where(x=>!x.IsDeleted && x.SalesInvoiceId==id).OrderBy(x=>x.PaymentDate).ToListAsync();
    }

    public async Task<List<SalesInvoice>> OpenInvoicesAsync(long customerId)
    {
        var db=await DbAsync();
        return await db.Table<SalesInvoice>().Where(x=>!x.IsDeleted && x.Status==InvoiceStatus.Posted &&
            x.CustomerId==customerId && x.AmountDue>0).OrderBy(x=>x.InvoiceDate).ToListAsync();
    }

    public async Task AddCustomerPaymentAsync(long customerId, long? invoiceId, decimal amount, PaymentMethod method, string? reference)
    {
        if (!_session.CanRecordPayments) throw new InvalidOperationException("تسجيل الدفعات متاح للمدير أو المحاسب.");
        if (amount <= 0) throw new InvalidOperationException("مبلغ الدفعة يجب أن يكون أكبر من صفر.");
        await WriteAsync(db =>
        {
            CheckPayment(amount,method);
            if(db.Find<Customer>(customerId) is not {IsDeleted:false}) throw new InvalidOperationException("العميل غير موجود.");
            var payment = new CustomerPayment
            {
                CustomerId = customerId,
                SalesInvoiceId = invoiceId,
                Amount = amount,
                PaymentMethod = method,
                ReferenceNumber = reference,
                PaymentDate = DateTime.Now
            };
            db.Insert(payment);
            if (invoiceId.HasValue)
            {
                var invoice = db.Find<SalesInvoice>(invoiceId.Value)
                    ?? throw new InvalidOperationException("الفاتورة غير موجودة.");
                if(invoice.IsDeleted || invoice.Status!=InvoiceStatus.Posted || invoice.CustomerId!=customerId ||
                   amount>invoice.AmountDue || invoice.InvoiceDate.Date>DateTime.Today)
                    throw new InvalidOperationException("راجع العميل وحالة الفاتورة وتاريخها والمبلغ المتبقي.");
                invoice.AmountPaid = invoice.AmountPaid + amount;
                invoice.AmountDue = Math.Max(0, invoice.GrossAmount - invoice.AmountPaid);
                invoice.PaymentStatus = invoice.AmountDue == 0 ? PaymentStatus.Paid :
                    invoice.AmountPaid > 0 ? PaymentStatus.Partial : PaymentStatus.Unpaid;
                invoice.UpdatedAt = DateTime.Now;
                db.Update(invoice);
            }
            db.Insert(Audit("تسجيل دفعة عميل", nameof(CustomerPayment), payment.Id, null, payment));
        });
    }

    public async Task<List<Creditor>> GetCreditorsAsync(bool activeOnly = false)
    {
        var db = await DbAsync();
        var rows = await db.Table<Creditor>().Where(x => !x.IsDeleted).OrderBy(x => x.Name).ToListAsync();
        return activeOnly ? rows.Where(x => x.IsActive).ToList() : rows;
    }

    public async Task SaveCreditorAsync(Creditor model)
    {
        if (string.IsNullOrWhiteSpace(model.Name)) throw new InvalidOperationException("اسم الدائن مطلوب.");
        await WriteAsync(db =>
        {
            if (model.Id == 0)
            {
                model.Name = model.Name.Trim();
                model.CreatedAt=DateTime.Now;
                model.IsDeleted=false;
                db.Insert(model);
                db.Insert(Audit("إضافة", nameof(Creditor), model.Id, null, model));
            }
            else
            {
                EnsureAdmin();
                var old = db.Find<Creditor>(model.Id) ?? throw new InvalidOperationException("الدائن غير موجود.");
                if(old.IsDeleted) throw new InvalidOperationException("لا يمكن تعديل دائن محذوف.");
                model.IsDeleted=false;
                model.CreatedAt = old.CreatedAt;
                model.UpdatedAt = DateTime.Now;
                db.Update(model);
                db.Insert(Audit("تعديل", nameof(Creditor), model.Id, old, model));
            }
        });
    }

    public async Task DeleteCreditorAsync(long id)
    {
        EnsureAdmin();
        await WriteAsync(db =>
        {
            var item = db.Find<Creditor>(id);
            if (item is null) return;
            if(db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM CultivationExpenses WHERE CreditorId=?)",id)!=0) throw new InvalidOperationException("لا يمكن حذف سجل مرتبط بحركات مالية.");
            item.IsDeleted = true;
            item.IsActive = false;
            item.UpdatedAt = DateTime.Now;
            db.Update(item);
            db.Insert(Audit("حذف منطقي", nameof(Creditor), id, item, null));
        });
    }

    public async Task<List<CultivationExpenseType>> GetCultivationTypesAsync()
    {
        var db = await DbAsync();
        return await db.Table<CultivationExpenseType>().Where(x => !x.IsDeleted && x.IsActive).OrderBy(x => x.Name).ToListAsync();
    }

    public async Task<List<CultivationExpenseRow>> GetCultivationExpensesAsync(long? farmId, int year)
    {
        var db = await DbAsync();
        var from = new DateTime(year, 1, 1);
        var to = from.AddYears(1);
        var expenses = await db.Table<CultivationExpense>()
            .Where(x => !x.IsDeleted && x.ExpenseDate >= from && x.ExpenseDate < to)
            .OrderByDescending(x => x.ExpenseDate).ToListAsync();

        if (farmId.HasValue && farmId.Value > 0)
            expenses = expenses.Where(x => x.FarmId == farmId.Value).ToList();

        var farms = (await GetFarmsAsync()).ToDictionary(x => x.Id, x => x.Name);
        var types = (await GetCultivationTypesAsync()).ToDictionary(x => x.Id, x => x.Name);
        var creditors = (await GetCreditorsAsync()).ToDictionary(x => x.Id, x => x.Name);

        return expenses.Select(x => new CultivationExpenseRow
        {
            Expense = x,
            FarmName = farms.GetValueOrDefault(x.FarmId, "غير معروف"),
            ExpenseTypeName = types.GetValueOrDefault(x.ExpenseTypeId, "غير معروف"),
            CreditorName = x.CreditorId.HasValue ? creditors.GetValueOrDefault(x.CreditorId.Value, "غير معروف") : string.Empty
        }).ToList();
    }

    public async Task SaveCultivationExpenseAsync(CultivationExpense model)
    {
        if (model.FarmId <= 0 || model.ExpenseTypeId <= 0 || model.Amount <= 0)
            throw new InvalidOperationException("اختر المزرعة والنوع وأدخل مبلغًا صحيحًا.");
        if(!Enum.IsDefined(model.PaymentType) || !ValidDate(model.ExpenseDate) ||
           model.DueDate?.Date<model.ExpenseDate.Date)
            throw new InvalidOperationException("راجع طريقة السداد وتاريخ المصروف والاستحقاق. لا يُرحّل مصروف بتاريخ مستقبلي.");

        if (model.PaymentType == CultivationExpensePaymentType.Cash)
        {
            model.PaidAmount = model.Amount;
            model.CreditorId = null;
            model.DueDate = null;
            model.DebtStatus = CultivationDebtStatus.NoDebt;
        }
        else
        {
            if (!model.CreditorId.HasValue || model.CreditorId <= 0)
                throw new InvalidOperationException("اختر الدائن عند تسجيل خسارة آجلة.");
            if (model.PaidAmount < 0 || model.PaidAmount > model.Amount)
                throw new InvalidOperationException("المبلغ المدفوع غير صحيح.");
            model.DebtStatus = model.PaidAmount <= 0 ? CultivationDebtStatus.Unpaid :
                model.PaidAmount >= model.Amount ? CultivationDebtStatus.Paid : CultivationDebtStatus.Partial;
        }

        if (string.IsNullOrWhiteSpace(model.ReceiptNumber))
            model.ReceiptNumber = $"CE-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";

        await WriteAsync(db =>
        {
            if(!ValidMoney(model.Amount)||!ValidMoney(model.PaidAmount) || db.Find<Farm>(model.FarmId) is not {IsDeleted:false}
               || db.Find<CultivationExpenseType>(model.ExpenseTypeId) is not {IsDeleted:false}
               || (model.CreditorId is long creditor && db.Find<Creditor>(creditor) is not {IsDeleted:false}))
                throw new InvalidOperationException("راجع المزرعة ونوع المصروف والدائن ودقة المبلغ.");
            if (model.Id == 0)
            {
                model.CreatedAt=DateTime.Now;
                model.IsDeleted=false;
                db.Insert(model);
                db.Insert(Audit("إضافة خسارة تربية", nameof(CultivationExpense), model.Id, null, model));
            }
            else
            {
                EnsureAdmin();
                var old = db.Find<CultivationExpense>(model.Id)
                    ?? throw new InvalidOperationException("الخسارة غير موجودة.");
                if(old.IsDeleted || old.FarmId!=model.FarmId || db.ExecuteScalar<int>("SELECT COUNT(*) FROM CultivationDebtPayments WHERE CultivationExpenseId=? AND IsDeleted=0",model.Id)>0)
                    throw new InvalidOperationException("تعذر تغيير المزرعة أو تعديل مصروف محذوف أو مرتبط بسداد.");
                model.IsDeleted=false;
                model.CreatedAt = old.CreatedAt;
                model.UpdatedAt = DateTime.Now;
                db.Update(model);
                db.Insert(Audit("تعديل خسارة تربية", nameof(CultivationExpense), model.Id, old, model));
            }
        });
    }

    public async Task DeleteCultivationExpenseAsync(long id)
    {
        EnsureAdmin();
        await WriteAsync(db =>
        {
            var item = db.Find<CultivationExpense>(id);
            if (item is null) return;
            if(db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM CultivationDebtPayments WHERE CultivationExpenseId=? AND IsDeleted=0)",id)!=0) throw new InvalidOperationException("لا يمكن حذف سجل مرتبط بحركات مالية.");
            item.IsDeleted = true;
            item.UpdatedAt = DateTime.Now;
            db.Update(item);
            db.Insert(Audit("حذف خسارة تربية", nameof(CultivationExpense), id, item, null));
        });
    }

    public async Task AddCultivationDebtPaymentAsync(long expenseId, decimal amount, PaymentMethod method, string? reference)
    {
        if (!_session.CanRecordPayments) throw new InvalidOperationException("تسجيل الدفعات متاح للمدير أو المحاسب.");
        if (amount <= 0) throw new InvalidOperationException("أدخل مبلغًا صحيحًا.");

        await WriteAsync(db =>
        {
            var expense = db.Find<CultivationExpense>(expenseId)
                ?? throw new InvalidOperationException("الخسارة غير موجودة.");
            CheckPayment(amount,method);
            if(expense.IsDeleted || expense.CreditorId is null || expense.ExpenseDate.Date>DateTime.Today)
                throw new InvalidOperationException("راجع تاريخ المصروف وحالة الدائن.");
            var outstanding = Math.Max(0, expense.Amount - expense.PaidAmount);
            if (amount > outstanding) throw new InvalidOperationException($"الدفعة أكبر من المتبقي ({outstanding:N2}).");

            var payment = new CultivationDebtPayment
            {
                CultivationExpenseId = expense.Id,
                CreditorId = expense.CreditorId ?? 0,
                Amount = amount,
                PaymentMethod = method,
                ReferenceNumber = reference,
                PaymentDate = DateTime.Now
            };
            db.Insert(payment);
            expense.PaidAmount += amount;
            expense.DebtStatus = expense.PaidAmount >= expense.Amount ? CultivationDebtStatus.Paid : CultivationDebtStatus.Partial;
            expense.UpdatedAt = DateTime.Now;
            db.Update(expense);
            db.Insert(Audit("سداد دين تربية", nameof(CultivationDebtPayment), payment.Id, null, payment));
        });
    }


    public async Task<List<CultivationDebtPayment>> GetCultivationDebtPaymentsAsync(IEnumerable<long> expenseIds)
    {
        var ids = expenseIds.Distinct().ToHashSet();
        if (ids.Count == 0) return [];
        var db = await DbAsync();
        var rows = await db.Table<CultivationDebtPayment>()
            .Where(x => !x.IsDeleted)
            .OrderBy(x => x.PaymentDate).ToListAsync();
        return rows.Where(x => ids.Contains(x.CultivationExpenseId)).ToList();
    }


    public async Task<List<QatType>> GetQatTypesAsync()
    {
        var db = await DbAsync();
        return await db.Table<QatType>().Where(x => !x.IsDeleted && x.IsActive).OrderBy(x => x.Name).ToListAsync();
    }

    public async Task<List<DailyExpenseType>> GetDailyExpenseTypesAsync()
    {
        var db = await DbAsync();
        return await db.Table<DailyExpenseType>().Where(x => !x.IsDeleted && x.IsActive).OrderBy(x => x.Name).ToListAsync();
    }

    public async Task<InvoiceEditorModel> GetInvoiceEditorAsync(long id)
    {
        var details=await GetInvoiceDetailsAsync(id);
        var invoice=details.Invoice;
        var items=details.Items;
        var expenses=details.Expenses;

        return new InvoiceEditorModel
        {
            Id = invoice.Id, InvoiceNumber = invoice.InvoiceNumber, FarmId = invoice.FarmId, CustomerId = invoice.CustomerId,
            InvoiceDate = invoice.InvoiceDate, PaymentDueDate = invoice.PaymentDueDate,
            BuyerName = invoice.BuyerName, BuyerPhone = invoice.BuyerPhone,
            ZakatPercent = invoice.ZakatPercent, ZakatAfterExpenses = invoice.ZakatAfterExpenses, CashPortion=invoice.InitialCash??0, AmountPaid = invoice.AmountPaid,
            PaymentMethod = invoice.PaymentMethod, Notes = invoice.Notes,
            Items = items.Select(x => new InvoiceItemInput
            {
                QatTypeId = x.QatTypeId, Quantity = x.Quantity, UnitPrice = x.UnitPrice
            }).ToList(),
            Expenses = expenses.Select(x => new InvoiceExpenseInput
            {
                ExpenseTypeId = x.ExpenseTypeId, Amount = x.Amount, Notes = x.Notes
            }).ToList()
        };
    }

    public async Task<long> SaveInvoiceAsync(InvoiceEditorModel model, SaleBasis? expectedBasis=null)
    {
        if (model.ZakatPercent < 0m || model.ZakatPercent > 100m) throw new InvalidOperationException("نسبة الزكاة يجب أن تكون بين صفر ومائة.");
        if (model.FarmId <= 0) throw new InvalidOperationException("اختر المزرعة.");
        if (model.Items.Count == 0 || model.Items.Any(x => x.QatTypeId <= 0 || x.Quantity <= 0 || x.UnitPrice <= 0 || !ValidMoney(x.UnitPrice)))
            throw new InvalidOperationException("أدخل صنفًا واحدًا صحيحًا على الأقل.");
        if (model.Expenses.Any(x => x.ExpenseTypeId <= 0 || x.Amount <= 0 || !ValidMoney(x.Amount)))
            throw new InvalidOperationException("حدد نوع كل مصروف وأدخل مبلغًا موجبًا بمنزلتين عشريتين أو احذف السطر غير المستخدم.");
        if (model.AmountPaid < 0 || model.AmountPaid > model.GrossAmount)
            throw new InvalidOperationException("المبلغ المدفوع غير صحيح.");

        long savedId=0;
        await WriteAsync(db =>
        {
            if(!ValidMoney(model.GrossAmount)||!ValidMoney(model.AmountPaid)||!ValidMoney(model.TotalExpenses) ||
               model.Items.Any(x=>!ValidMoney(x.UnitPrice) || db.Find<QatType>(x.QatTypeId) is not {IsDeleted:false}) ||
               !ValidDate(model.InvoiceDate) || model.PaymentDueDate?.Date < model.InvoiceDate.Date || !Enum.IsDefined(model.PaymentMethod) ||
               (model.CustomerId is long customer && db.Find<Customer>(customer) is not {IsDeleted:false}))
                throw new InvalidOperationException("راجع أصناف الفاتورة والعميل والتواريخ وقيم المبالغ.");
            if(model.AmountDue>0 && model.CustomerId is null)
                throw new InvalidOperationException("اختر حساب العميل لقيد الرصيد المتبقي عليه.");
            if(model.PaymentMethod==PaymentMethod.Credit && model.AmountPaid>0)
                throw new InvalidOperationException("حدد طريقة قبض الجزء المدفوع أو اختر الآجل بدون دفعة.");
            if(model.PaymentMethod==PaymentMethod.Mixed && (!ValidMoney(model.CashPortion)||model.CashPortion<=0||model.CashPortion>=model.AmountPaid))
                throw new InvalidOperationException("أدخل الجزء النقدي من الدفعة المختلطة، والباقي تحويل بنكي.");
            var farm = db.Find<Farm>(model.FarmId);
            if (farm is null || farm.IsDeleted || (model.Id == 0 && !farm.IsActive))
                throw new InvalidOperationException("اختر مزرعة موجودة ونشطة لإنشاء الفاتورة.");
            var allowedExpenseIds = db.Table<DailyExpenseType>().Where(x=>!x.IsDeleted).ToList().Select(x=>x.Id).ToHashSet();
            if (model.Expenses.Any(x=>!allowedExpenseIds.Contains(x.ExpenseTypeId)))
                throw new InvalidOperationException("نوع المصروف غير موجود.");
            SalesInvoice invoice;
            if (model.Id == 0)
                invoice = new SalesInvoice { InvoiceNumber = $"INV-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}" };
            else
            {
                EnsureAdmin();
                invoice = db.Find<SalesInvoice>(model.Id)
                    ?? throw new InvalidOperationException("الفاتورة غير موجودة.");
            }

            if(model.Id!=0) CheckEditable(db,invoice);
            if (model.Id != 0 && invoice.FarmId != model.FarmId)
                throw new InvalidOperationException("لا يمكن نقل فاتورة محفوظة إلى مزرعة أخرى.");
            var policy=db.Find<FarmSettlementPolicy>(model.FarmId);
            if(policy is null && model.Id==0)
                throw new InvalidOperationException("يلزم تحديد ملكية المزرعة من قسم المزارع قبل اعتماد بيع جديد.");
            if(policy!=null && model.InvoiceDate.Date<policy.StartDate.Date &&
               (model.Id==0 || invoice.InvoiceDate.Date>=policy.StartDate.Date))
                throw new InvalidOperationException("تاريخ البيع يسبق بداية اتفاق المزرعة.");
            if(expectedBasis!=null && expectedBasis!=SaleBasis.Read(db,model.FarmId,model.Id,model.InvoiceDate))
                throw new InvalidOperationException("تغيّر رصيد الخسائر أو الاتفاق. راجع التقسيم المحدّث قبل الاعتماد.");
            var old = model.Id == 0 ? null : JsonSerializer.Serialize(invoice);
            var previousZakatAmount = invoice.ZakatAmount;
            invoice.FarmId = model.FarmId;
            invoice.CustomerId = model.CustomerId;
            invoice.InvoiceDate = model.InvoiceDate;
            invoice.PaymentDueDate = model.PaymentDueDate;
            invoice.BuyerName = model.BuyerName;
            invoice.BuyerPhone = model.BuyerPhone;
            invoice.GrossAmount = model.GrossAmount;
            invoice.ZakatPercent = model.ZakatPercent;
            invoice.ZakatAfterExpenses = model.ZakatAfterExpenses;
            invoice.ZakatAmount = model.ZakatAmount;
            invoice.TotalExpenses = model.TotalExpenses;
            invoice.NetAmount = model.NetAmount;
            invoice.AmountPaid = model.AmountPaid;
            invoice.AmountDue = model.AmountDue;
            invoice.PaymentMethod = model.PaymentMethod;
            invoice.InitialCash = model.PaymentMethod==PaymentMethod.Mixed ? model.CashPortion : null;
            invoice.PaymentStatus = invoice.AmountDue == 0 ? PaymentStatus.Paid :
                invoice.AmountPaid > 0 ? PaymentStatus.Partial : PaymentStatus.Unpaid;
            invoice.Notes = model.Notes;
            invoice.Status = InvoiceStatus.Posted;
            if (model.Id == 0 || previousZakatAmount != model.ZakatAmount)
            {
                invoice.ZakatStatus = model.ZakatAmount > 0 ? ZakatPaymentStatus.Pending : ZakatPaymentStatus.NotApplicable;
                invoice.ZakatPaidAt = null;
                invoice.ZakatPaymentReference = null;
            }
            invoice.UpdatedAt = model.Id == 0 ? null : DateTime.Now;

            if (model.Id == 0) db.Insert(invoice); else db.Update(invoice);

            var oldItems = db.Table<SalesInvoiceItem>().Where(x => x.InvoiceId == invoice.Id).ToList();
            var oldExpenses = db.Table<InvoiceExpense>().Where(x => x.InvoiceId == invoice.Id).ToList();
            foreach (var x in oldItems) db.Delete(x);
            foreach (var x in oldExpenses) db.Delete(x);

            foreach (var item in model.Items)
                db.Insert(new SalesInvoiceItem
                {
                    InvoiceId = invoice.Id, QatTypeId = item.QatTypeId,
                    Quantity = item.Quantity, UnitPrice = item.UnitPrice, TotalPrice = item.Total
                });

            foreach (var expense in model.Expenses)
                db.Insert(new InvoiceExpense
                {
                    InvoiceId = invoice.Id, ExpenseTypeId = expense.ExpenseTypeId,
                    Amount = expense.Amount, Notes = expense.Notes
                });

            db.Insert(Audit(model.Id == 0 ? "إنشاء فاتورة" : "تعديل فاتورة",
                nameof(SalesInvoice), invoice.Id, old, invoice));
            savedId = invoice.Id;
        });
        return savedId;
    }

    public async Task<List<InvoiceListRow>> GetInvoicesAsync(long? farmId, int year)
    {
        var from = new DateTime(year, 1, 1);
        var to = from.AddYears(1);
        List<InvoiceListRow> result=[];
        await _db.ReadSnapshotAsync(db=>
        {
            RequireCurrentUser(db);
            var query=db.Table<SalesInvoice>().Where(x=>!x.IsDeleted && x.InvoiceDate<to);
            if(farmId is long id && id>0)query=query.Where(x=>x.FarmId==id);
            var history=query.OrderByDescending(x=>x.InvoiceDate).ToList();
            var farms=db.Table<Farm>().Where(f=>!f.IsDeleted).ToList().ToDictionary(f=>f.Id,f=>f.Name);
            var customers=db.Table<Customer>().Where(x=>!x.IsDeleted && x.IsActive).ToList().ToDictionary(x=>x.Id,x=>x.Name);
            Dictionary<long,SettlementLine> splits=[];
            if(_session.CanRecordPayments)
            {
                foreach(var group in history.GroupBy(i=>i.FarmId))
                {
                    if(db.Find<FarmSettlementPolicy>(group.Key) is not { } policy)continue;
                    var costs=db.Table<CultivationExpense>().Where(x=>x.FarmId==policy.FarmId && x.ExpenseDate<to).ToList();
                    foreach(var line in FarmSettlement.Calculate(group,costs,policy))splits.Add(line.Invoice.Id,line);
                }
            }
            result=history.Where(i=>i.InvoiceDate>=from).Select(x=>new InvoiceListRow
            {
                Invoice=x,
                Split=splits.GetValueOrDefault(x.Id),
                FarmName=farms.GetValueOrDefault(x.FarmId,"غير معروف"),
                CustomerName=x.CustomerId.HasValue ? customers.GetValueOrDefault(x.CustomerId.Value,x.BuyerName??"نقدي")
                    : x.BuyerName??"نقدي"
            }).ToList();
        });
        return result;
    }

    public async Task CancelInvoiceAsync(long id)
    {
        EnsureAdmin();
        await WriteAsync(db =>
        {
            var invoice = db.Find<SalesInvoice>(id);
            if (invoice is null) return;
            CheckEditable(db,invoice);
            var old = JsonSerializer.Serialize(invoice);
            invoice.Status = InvoiceStatus.Cancelled;
            invoice.ZakatStatus = ZakatPaymentStatus.NotApplicable;
            invoice.UpdatedAt = DateTime.Now;
            db.Update(invoice);
            db.Insert(Audit("إلغاء فاتورة", nameof(SalesInvoice), id, old, invoice));
        });
    }

    public async Task ConfirmZakatPaidAsync(long id, string? reference)
    {
        if (!_session.CanRecordPayments) throw new InvalidOperationException("تأكيد الزكاة متاح للمدير أو المحاسب.");
        await WriteAsync(db =>
        {
            var invoice = db.Find<SalesInvoice>(id)
                ?? throw new InvalidOperationException("الفاتورة غير موجودة.");
            if(invoice.IsDeleted || invoice.Status!=InvoiceStatus.Posted || invoice.ZakatAmount<=0 ||
               invoice.ZakatStatus!=ZakatPaymentStatus.Pending || invoice.InvoiceDate.Date>DateTime.Today)
                throw new InvalidOperationException("لا توجد زكاة معلقة قابلة للسداد لهذه الفاتورة.");
            invoice.ZakatStatus = ZakatPaymentStatus.Paid;
            invoice.ZakatPaidAt = DateTime.Now;
            invoice.ZakatPaymentReference = reference;
            invoice.UpdatedAt = DateTime.Now;
            db.Update(invoice);
            db.Insert(Audit("تأكيد دفع الزكاة", nameof(SalesInvoice), id, null, invoice));
        });
    }

    public async Task<List<InvoiceListRow>> GetPendingZakatAsync()
    {
        var db = await DbAsync();
        var invoices = await db.Table<SalesInvoice>()
            .Where(x => !x.IsDeleted && x.Status == InvoiceStatus.Posted &&
                        x.ZakatStatus == ZakatPaymentStatus.Pending && x.ZakatAmount > 0)
            .OrderBy(x => x.InvoiceDate).ToListAsync();
        var farms = (await GetFarmsAsync()).ToDictionary(x => x.Id, x => x.Name);
        var customers = (await db.Table<Customer>().Where(x => !x.IsDeleted).ToListAsync())
            .ToDictionary(x => x.Id, x => x.Name);
        return invoices.Select(x => new InvoiceListRow
        {
            Invoice = x,
            FarmName = farms.GetValueOrDefault(x.FarmId, "غير معروف"),
            CustomerName = x.CustomerId.HasValue
                ? customers.GetValueOrDefault(x.CustomerId.Value, x.BuyerName ?? "نقدي")
                : x.BuyerName ?? "نقدي"
        }).ToList();
    }

    public async Task<DashboardSummary> GetDashboardAsync()
    {
        var today = DateTime.Today;
        var from = new DateTime(today.Year, 1, 1);
        var to = from.AddYears(1);
        DashboardSummary? result=null;
        await _db.ReadSnapshotAsync(db =>
        {
            RequireCurrentUser(db);
            var invoiceRows=db.Table<SalesInvoice>().Where(i=>!i.IsDeleted && i.Status==InvoiceStatus.Posted).ToList();
            var cultivationRows=db.Table<CultivationExpense>().Where(c=>!c.IsDeleted).ToList();
            var customers=db.Table<Customer>().Where(c=>!c.IsDeleted).ToList();
            var unallocatedReceipts=db.Table<CustomerPayment>().Where(p=>!p.IsDeleted && p.SalesInvoiceId==null).ToList();
            var invoices=invoiceRows.Where(i=>i.InvoiceDate>=from && i.InvoiceDate<to).ToList();
            var cultivation=cultivationRows.Where(c=>c.ExpenseDate>=from && c.ExpenseDate<to).ToList();
            var customerDebts=customers.Sum(c=>Math.Max(0m,c.OpeningBalance+
                invoiceRows.Where(i=>i.CustomerId==c.Id).Sum(i=>i.AmountDue)-
                unallocatedReceipts.Where(p=>p.CustomerId==c.Id).Sum(p=>p.Amount)));
            result=new DashboardSummary
            {
                Shares=_session.CanRecordPayments ? DashboardShares.Read(db,today,invoiceRows,cultivationRows) : [],
                SalesToday=invoices.Where(i=>i.InvoiceDate.Date==today).Sum(i=>i.GrossAmount),
                SalesYear=invoices.Sum(i=>i.GrossAmount),
                NetYear=invoices.Sum(i=>i.NetAmount)-cultivation.Sum(c=>c.Amount),
                CustomerDebts=customerDebts+invoiceRows.Where(i=>i.CustomerId is null).Sum(i=>i.AmountDue),
                CultivationDebts=cultivationRows.Sum(c=>Math.Max(0m,c.Amount-c.PaidAmount)),
                PendingZakat=invoiceRows.Where(i=>i.ZakatStatus==ZakatPaymentStatus.Pending).Sum(i=>i.ZakatAmount),
                InvoiceCountYear=invoices.Count,
                OverdueDebtCount=cultivationRows.Count(c=>c.Amount>c.PaidAmount && c.DueDate.HasValue && c.DueDate.Value.Date<today)
            };
        });
        return result!;
    }

    public async Task<AnalyticalCollectionReport> CollectionsAsync(long farmId,DateTime from,DateTime to)
    {
        if(from.Date>to.Date) throw new ArgumentException("نهاية فترة التحصيل تسبق بدايتها.");
        AnalyticalCollectionReport? report=null;
        await _db.ReadSnapshotAsync(c=>{
            var invoices=c.Table<SalesInvoice>().Where(x=>x.FarmId==farmId).ToList();
            var receipts=c.Query<CustomerPayment>("SELECT p.* FROM CustomerPayments p JOIN SalesInvoices i ON p.SalesInvoiceId=i.Id WHERE i.FarmId=?",farmId);
            report=AnalyticalCollections.Build(invoices,receipts,farmId,from,to);
        });
        return report!;
    }

    public async Task<AnnualFinanceSummary> GetAnnualFinanceSummaryAsync(long farmId, int year)
    {
        AnnualFinanceSummary? result=null;
        await _db.ReadSnapshotAsync(db=>result=BuildAnnualFinanceSummary(db,farmId,year));
        return result!;
    }

    private static AnnualFinanceSummary BuildAnnualFinanceSummary(SQLiteConnection db,long farmId,int year)
    {
        if(year<1 || year>=9999) throw new ArgumentOutOfRangeException(nameof(year),"السنة خارج النطاق المدعوم.");
        var from = new DateTime(year, 1, 1);
        var to = from.AddYears(1);
            var farm=db.Find<Farm>(farmId) ?? throw new InvalidOperationException("المزرعة غير موجودة.");
            var history=db.Table<SalesInvoice>().Where(i=>i.FarmId==farmId && !i.IsDeleted && i.Status==InvoiceStatus.Posted && i.InvoiceDate<to).ToList();
            var costs=db.Table<CultivationExpense>().Where(c=>c.FarmId==farmId && !c.IsDeleted && c.ExpenseDate<to).ToList();
            var invoices=history.Where(i=>i.InvoiceDate>=from).ToList();
            var cultivation=costs.Where(c=>c.ExpenseDate>=from).ToList();
            var receipts=db.Query<CustomerPayment>("SELECT p.* FROM CustomerPayments p JOIN SalesInvoices i ON p.SalesInvoiceId=i.Id WHERE i.FarmId=? AND p.IsDeleted=0",farmId);
            var debtPayments=db.Query<CultivationDebtPayment>("SELECT p.* FROM CultivationDebtPayments p JOIN CultivationExpenses c ON p.CultivationExpenseId=c.Id WHERE c.FarmId=? AND p.IsDeleted=0",farmId);
            var dated=AnalyticalCollections.Build(history,receipts,farmId,from,to.AddDays(-1));
            var gross=invoices.Sum(x=>x.GrossAmount);
            // Retain the separately labelled lifetime collection metric. Only receipts
            // through the reporting cutoff may support the historic liquidity estimate.
            var collected=invoices.Sum(x=>x.AmountPaid);
            var collectedAtCutoff=invoices.Sum(i=>i.AmountPaid-receipts.Where(p=>p.SalesInvoiceId==i.Id && p.PaymentDate>=to).Sum(p=>p.Amount));
            var invoiceExpenses=invoices.Sum(x=>x.TotalExpenses);
            var zakat=invoices.Sum(x=>x.ZakatAmount);
            var cultivationTotal=cultivation.Sum(x=>x.Amount);
            var cultivationPaidAtCutoff=cultivation.Sum(c=>c.PaidAmount-debtPayments.Where(p=>p.CultivationExpenseId==c.Id && p.PaymentDate>=to).Sum(p=>p.Amount));
            var cultivationDebtAtCutoff=cultivationTotal-cultivationPaidAtCutoff;
            var paidZakatAtCutoff=invoices.Where(i=>i.ZakatStatus==ZakatPaymentStatus.Paid &&
                (i.ZakatPaidAt??i.InvoiceDate)<to).Sum(i=>i.ZakatAmount);
            var reservedZakat=zakat-paidZakatAtCutoff;
            var movements=db.Table<FarmPartnerMovement>().Where(m=>m.FarmId==farmId && m.Day>=from && m.Day<to).ToList();
            var partnerCashOut=movements.Where(m=>m.FundingAccount is "cash" or "bank").Sum(m=>
                m.Kind is "advance" or "obligation" or "payout" ? FarmSettlement.Money(m.Amount) :
                m.Kind=="repayment" ? -FarmSettlement.Money(m.Amount) : 0m);
            var cashAvailable=collectedAtCutoff-paidZakatAtCutoff-cultivationPaidAtCutoff-invoiceExpenses-partnerCashOut;
            var policy=db.Find<FarmSettlementPolicy>(farmId);
            var distributable=policy is null?0m:FarmSettlement.Calculate(history,costs,policy)
                .Where(x=>x.Invoice.InvoiceDate>=from).Sum(x=>x.Distributable);
            // Recovered opening losses can still leave cash in the bank after all
            // earned profit was distributed. That cash must not recreate profit.
            distributable=Math.Max(0m,distributable-movements.Where(m=>m.Kind=="payout").Sum(m=>FarmSettlement.Money(m.Amount)));
            var journal=GeneralJournal.Read(db,DateTime.MinValue,to.AddDays(-1));
            var cashAndBank=journal.Balances.Where(b=>b.Code is "101" or "102").Sum(b=>(decimal)b.EndDr-b.EndCr)/100m;
            var liabilities=journal.Balances.Where(b=>b.Code is "201" or "202").Sum(b=>(decimal)b.EndCr)/100m;
            // The cash/bank ceiling is shared across farms. This is an estimate from
            // recorded transactions, not a promise that each farm owns the same cash.
            var safe=dated.UnreconciledInvoices.Count>0?0m:Math.Max(0m,Math.Min(distributable,
                Math.Min(cashAvailable-cultivationDebtAtCutoff-reservedZakat,cashAndBank-liabilities)));
            return new AnnualFinanceSummary
            {
                FarmName=farm.Name,Year=year,GrossSales=gross,CollectedSales=collected,
                CollectedDuringYear=dated.Total,CollectionIssues=dated.UnreconciledInvoices,
                InvoiceExpenses=invoiceExpenses,Zakat=zakat,CultivationExpenses=cultivationTotal,
                CultivationDebtOutstanding=cultivation.Sum(c=>Math.Max(0,c.Amount-c.PaidAmount)),
                AccountingProfit=gross-invoiceExpenses-zakat-cultivationTotal,SafeDistributableProfit=FarmSettlement.Money(safe)
            };
    }

    public async Task<AnnualReportData> GetAnnualReportDataAsync(long farmId,int year)
    {
        AnnualReportData? result=null;
        await _db.ReadSnapshotAsync(db =>
        {
            var summary=BuildAnnualFinanceSummary(db,farmId,year);
            var from=new DateTime(year,1,1);
            var to=from.AddYears(1);
            var farm=db.Find<Farm>(farmId) ?? throw new InvalidOperationException("المزرعة غير موجودة.");
            var invoices=db.Query<SalesInvoice>("SELECT * FROM SalesInvoices WHERE FarmId=? AND IsDeleted=0 AND InvoiceDate>=? AND InvoiceDate<? ORDER BY InvoiceDate,Id",farmId,from,to);
            var items=db.Query<SalesInvoiceItem>("SELECT p.* FROM SalesInvoiceItems p JOIN SalesInvoices i ON i.Id=p.InvoiceId WHERE i.FarmId=? AND i.IsDeleted=0 AND p.IsDeleted=0 AND i.InvoiceDate>=? AND i.InvoiceDate<? ORDER BY p.Id",farmId,from,to).ToLookup(i=>i.InvoiceId);
            var expenses=db.Query<InvoiceExpense>("SELECT p.* FROM InvoiceExpenses p JOIN SalesInvoices i ON i.Id=p.InvoiceId WHERE i.FarmId=? AND i.IsDeleted=0 AND p.IsDeleted=0 AND i.InvoiceDate>=? AND i.InvoiceDate<? ORDER BY p.Id",farmId,from,to).ToLookup(e=>e.InvoiceId);
            var receipts=db.Query<CustomerPayment>("SELECT p.* FROM CustomerPayments p JOIN SalesInvoices i ON i.Id=p.SalesInvoiceId WHERE i.FarmId=? AND i.IsDeleted=0 AND p.IsDeleted=0 AND i.InvoiceDate>=? AND i.InvoiceDate<? ORDER BY p.PaymentDate,p.Id",farmId,from,to).ToLookup(p=>p.SalesInvoiceId);
            var customers=db.Table<Customer>().ToList().ToDictionary(c=>c.Id);
            var qatTypes=db.Table<QatType>().ToList().ToDictionary(q=>q.Id,q=>q.Name);
            var expenseTypes=db.Table<DailyExpenseType>().ToList().ToDictionary(e=>e.Id,e=>e.Name);
            var documents=invoices.Select(i=>new InvoiceReportData(i,farm,
                i.CustomerId is long customer?customers.GetValueOrDefault(customer):null,
                items[i.Id].ToList(),expenses[i.Id].ToList(),qatTypes,expenseTypes,receipts[i.Id].ToList())).ToList();
            var cultivation=db.Query<CultivationExpense>("SELECT * FROM CultivationExpenses WHERE FarmId=? AND IsDeleted=0 AND ExpenseDate>=? AND ExpenseDate<? ORDER BY ExpenseDate,Id",farmId,from,to);
            var cultivationTypes=db.Table<CultivationExpenseType>().ToList().ToDictionary(c=>c.Id,c=>c.Name);
            var creditors=db.Table<Creditor>().ToList().ToDictionary(c=>c.Id,c=>c.Name);
            var rows=cultivation.Select(c=>new CultivationExpenseRow
            {
                Expense=c,FarmName=farm.Name,ExpenseTypeName=cultivationTypes.GetValueOrDefault(c.ExpenseTypeId,"غير معروف"),
                CreditorName=c.CreditorId is long creditor?creditors.GetValueOrDefault(creditor,"غير معروف"):""
            }).ToList();
            var payments=db.Query<CultivationDebtPayment>("SELECT p.* FROM CultivationDebtPayments p JOIN CultivationExpenses c ON c.Id=p.CultivationExpenseId WHERE c.FarmId=? AND c.IsDeleted=0 AND p.IsDeleted=0 AND c.ExpenseDate>=? AND c.ExpenseDate<? ORDER BY p.PaymentDate,p.Id",farmId,from,to);
            result=new AnnualReportData(summary,documents,rows,payments);
        });
        return result!;
    }

    public async Task<AnalyticalReportData> GetAnalyticalReportDataAsync(long farmId,DateTime from,DateTime to,long? singleInvoiceId=null)
    {
        AnalyticalReportData? result=null;
        await _db.ReadSnapshotAsync(db =>
        {
            var farm=db.Find<Farm>(farmId) ?? throw new InvalidOperationException("المزرعة غير موجودة.");
            var policy=db.Find<FarmSettlementPolicy>(farmId) ?? throw new InvalidOperationException("اعتمد اتفاق الشراكة قبل عرض التصفية.");
            from=from.Date;to=to.Date;
            var farmInvoices=db.Table<SalesInvoice>().Where(i=>i.FarmId==farmId).ToList();
            if(singleInvoiceId is long invoiceId)
            {
                var selected=farmInvoices.SingleOrDefault(i=>i.Id==invoiceId && !i.IsDeleted && i.Status==InvoiceStatus.Posted)
                    ?? throw new InvalidOperationException("الفاتورة غير متاحة للتصفية. حدّث التقرير.");
                from=to=selected.InvoiceDate.Date;
            }
            if(to<from || to<policy.StartDate.Date) throw new InvalidOperationException("راجع فترة التصفية وتاريخ بداية الاتفاق.");
            if(from<policy.StartDate.Date)from=policy.StartDate.Date;
            var invoices=farmInvoices.Where(i=>!i.IsDeleted && i.Status==InvoiceStatus.Posted &&
                i.InvoiceDate.Date>=policy.StartDate.Date && i.InvoiceDate.Date<=to).ToList();
            var costs=db.Table<CultivationExpense>().Where(c=>c.FarmId==farmId && !c.IsDeleted).ToList()
                .Where(c=>c.ExpenseDate.Date>=policy.StartDate.Date && c.ExpenseDate.Date<=to).ToList();
            var all=FarmSettlement.Calculate(invoices,costs,policy);
            var rows=all.Where(l=>l.Invoice.InvoiceDate.Date>=from).ToList();
            var prior=all.Where(l=>l.Invoice.InvoiceDate.Date<from).ToList();
            var opening=FarmSettlement.Money(policy.OpeningLoss+
                costs.Where(c=>c.ExpenseDate.Date<from).Sum(c=>FarmSettlement.Money(Math.Max(0,c.Amount)))+
                prior.Sum(l=>l.AddedLoss)-prior.Sum(l=>l.Recovery));
            var newLoss=FarmSettlement.Money(costs.Where(c=>c.ExpenseDate.Date>=from).Sum(c=>FarmSettlement.Money(Math.Max(0,c.Amount)))+rows.Sum(l=>l.AddedLoss));
            var closing=FarmSettlement.Money(opening+newLoss-rows.Sum(l=>l.Recovery));
            var movements=db.Table<FarmPartnerMovement>().Where(m=>m.FarmId==farmId).ToList().Where(m=>m.Day.Date<=to);
            var allPartner=PartnerSettlement.Calculate(all,movements,policy);
            var partnerRows=allPartner.Where(e=>e.Day>=from).ToList();
            var partnerOpening=allPartner.LastOrDefault(e=>e.Day<from)?.Balance??0;
            var partnerClosing=allPartner.LastOrDefault()?.Balance??0;
            if(singleInvoiceId is long selectedId)
            {
                var row=all.SingleOrDefault(l=>l.Invoice.Id==selectedId)
                    ?? throw new InvalidOperationException("الفاتورة تسبق اتفاق التصفية أو تغيرت حالتها.");
                rows=[row];opening=row.Opening;newLoss=row.AddedLoss;closing=row.Closing;
                var index=allPartner.FindIndex(e=>e.InvoiceId==selectedId);
                if(index<0) throw new InvalidOperationException("تعذرت مطابقة الفاتورة مع جاري الشريك.");
                var previous=index-1;
                while(previous>=0 && allPartner[previous].InvoiceId==0)previous--;
                partnerRows=allPartner.Skip(previous+1).Take(index-previous).ToList();
                partnerOpening=previous>=0?allPartner[previous].Balance:0;
                partnerClosing=allPartner[index].Balance;
            }
            var payments=db.Query<CustomerPayment>("SELECT p.* FROM CustomerPayments p JOIN SalesInvoices i ON i.Id=p.SalesInvoiceId WHERE i.FarmId=? AND p.IsDeleted=0",farmId);
            var collections=AnalyticalCollections.Build(farmInvoices,payments,farmId,from,to);
            var documents=rows.ToDictionary(row=>row.Invoice.Id,row=>ReadInvoiceReportData(db,row.Invoice.Id));
            result=new AnalyticalReportData(farm.Name,from,to,policy,rows,opening,newLoss,closing,collections,
                allPartner,partnerRows,partnerOpening,partnerClosing,documents,singleInvoiceId.HasValue);
        });
        return result!;
    }

    public Task SaveSettlementPolicyAsync(FarmSettlementPolicy policy) => WriteAsync(db=>InsertPolicy(db,policy));

    private void InsertPolicy(SQLiteConnection db,FarmSettlementPolicy policy)
    {
        if(!_session.CanRecordPayments) throw new InvalidOperationException("اعتماد الملكية متاح للمدير أو المحاسب.");
        static bool Rate(decimal p)=>p>=0 && p<=100 && p==decimal.Round(p,2);
        if(policy.FarmId<=0 || !ValidDate(policy.StartDate) || !ValidMoney(policy.OpeningLoss) ||
           !Rate(policy.OwnerPercent) || !Rate(policy.ShareOfPartnerPercent))
            throw new InvalidOperationException("راجع تاريخ بداية التصفية ونسب الشراكة والخسارة الافتتاحية.");
        if(db.Find<Farm>(policy.FarmId) is not {IsDeleted:false})
            throw new InvalidOperationException("المزرعة غير موجودة.");
        if(db.Find<FarmSettlementPolicy>(policy.FarmId) is not null)
            throw new InvalidOperationException("اتفاق الشراكة معتمد مسبقًا ولا يمكن استبداله بعد احتساب الحقوق.");
        policy.StartDate=policy.StartDate.Date;
        db.Insert(policy);
        GeneralJournal.Read(db,DateTime.MinValue,DateTime.MaxValue);
        db.Insert(Audit("اعتماد ملكية المزرعة",nameof(FarmSettlementPolicy),policy.FarmId,null,policy));
    }

    public async Task<long> SavePartnerMovementAsync(FarmPartnerMovement movement)
    {
        if(!_session.CanRecordPayments) throw new InvalidOperationException("تسجيل سند الشريك متاح للمدير أو المحاسب.");
        if(movement.Id!=0 || movement.FarmId<=0 || !ValidDate(movement.Day) || movement.Amount<=0 || !ValidMoney(movement.Amount) ||
           string.IsNullOrWhiteSpace(movement.Memo) || movement.Memo.Trim().Length>500 ||
           string.IsNullOrWhiteSpace(movement.Reference) || movement.Reference.Trim().Length>100 ||
           string.IsNullOrWhiteSpace(movement.FundingSource) || movement.FundingSource.Trim().Length>200)
            throw new InvalidOperationException("راجع التاريخ والمبلغ والبيان ورقم السند ومصدر التمويل. السند المرحّل لا يُستبدل.");
        if(movement.Kind is not ("capital" or "advance" or "obligation" or "payout" or "repayment" or "opening-credit" or "opening-debt"))
            throw new InvalidOperationException("نوع سند الشريك غير صالح.");
        var fundedMovement=movement.Kind is "advance" or "obligation" or "payout" or "repayment";
        if(fundedMovement && movement.FundingAccount is not ("cash" or "bank" or "personal"))
            throw new InvalidOperationException("حدد الصندوق أو البنك أو التمويل الشخصي للسند.");
        if(movement.Kind=="capital" ? !ValidMoney(movement.PartnerFunded) || movement.PartnerFunded>movement.Amount : movement.PartnerFunded!=0)
            throw new InvalidOperationException("مساهمة الشريك في تمويل التحسين غير صحيحة.");
        long savedId=0;
        await WriteAsync(db =>
        {
            var policy=db.Find<FarmSettlementPolicy>(movement.FarmId)
                ?? throw new InvalidOperationException("اعتمد اتفاق الشراكة قبل تسجيل السند.");
            if(db.Find<Farm>(movement.FarmId) is not {IsDeleted:false} || movement.Day.Date<policy.StartDate.Date)
                throw new InvalidOperationException("راجع المزرعة وتاريخ بداية التصفية.");
            var existing=db.Table<FarmPartnerMovement>().Where(x=>x.FarmId==movement.FarmId).ToList();
            if(existing.Any(x=>string.Equals(x.Reference?.Trim(),movement.Reference.Trim(),StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("رقم سند الشريك مستخدم من قبل.");
            if(movement.Kind.StartsWith("opening",StringComparison.Ordinal) &&
                (movement.Day.Date!=policy.StartDate.Date || existing.Any(x=>x.Kind.StartsWith("opening",StringComparison.Ordinal))))
                throw new InvalidOperationException("الرصيد الافتتاحي يسجّل مرة واحدة في تاريخ بداية التصفية.");
            var saved=new FarmPartnerMovement
            {
                FarmId=movement.FarmId,Day=movement.Day.Date,Kind=movement.Kind,Amount=movement.Amount,
                PartnerFunded=movement.PartnerFunded,Memo=movement.Memo.Trim(),Reference=movement.Reference.Trim(),
                FundingSource=movement.FundingSource.Trim(),FundingAccount=fundedMovement?movement.FundingAccount:"",
                UserId=_session.CurrentUser!.Id
            };
            if(saved.Kind=="payout")
            {
                var invoices=db.Table<SalesInvoice>().Where(i=>i.FarmId==saved.FarmId).ToList();
                var costs=db.Table<CultivationExpense>().Where(c=>c.FarmId==saved.FarmId).ToList();
                var lines=FarmSettlement.Calculate(invoices,costs,policy);
                var statement=PartnerSettlement.Calculate(lines,existing.Append(saved),policy);
                // Recognition is by calendar day. Include same-day sales after loss
                // recovery, and recheck later payout days so a backdated withdrawal
                // cannot consume the same earned right a second time. Explicit
                // advances may still create debt on dates without a payout.
                if(statement.Where(e=>e.Day>=saved.Day).GroupBy(e=>e.Day).Any(day=>
                    day.Any(e=>e.Movement?.Kind=="payout") && day.Last().Balance<0))
                    throw new InvalidOperationException("مبلغ دفعة المستحقات يتجاوز رصيد الشريك بعد استرداد الخسائر، أو يخل بتغطية دفعة لاحقة. سجّل السلفة صراحةً عند إنشاء دين على الشريك.");
            }
            db.Insert(saved);
            GeneralJournal.Read(db,DateTime.MinValue,DateTime.MaxValue);
            db.Insert(Audit("ترحيل سند الشريك",nameof(FarmPartnerMovement),saved.Id,null,saved));
            savedId=saved.Id;
        });
        return savedId;
    }

    public async Task<string> SaveVoucherAsync(LedgerVoucher voucher)
    {
        if(!_session.CanRecordPayments) throw new InvalidOperationException("ترحيل سند اليومية متاح للمدير أو المحاسب.");
        if(!Ledger.ManualAccounts.Contains(voucher.Debit) || !Ledger.ManualAccounts.Contains(voucher.Credit) ||
           voucher.Debit==voucher.Credit || voucher.Cents<=0 || voucher.Cents>Ledger.MaximumAmount*100m ||
           voucher.Day<=0 || voucher.Day>DateTime.MaxValue.Ticks ||
           string.IsNullOrWhiteSpace(voucher.Memo) || voucher.Memo.Trim().Length>200)
            throw new InvalidOperationException("اختر حسابين مختلفين وراجع البيان والمبلغ والتاريخ.");
        if(!ValidDate(new DateTime(voucher.Day))) throw new InvalidOperationException("لا يُرحّل سند بتاريخ مستقبلي.");
        var id=string.IsNullOrEmpty(voucher.Id)?Guid.NewGuid().ToString("N"):voucher.Id;
        if(!Guid.TryParseExact(id,"N",out _)) throw new InvalidOperationException("معرّف السند غير صالح.");
        await WriteAsync(db =>
        {
            if(db.Find<LedgerVoucher>(id) is not null) throw new InvalidOperationException("السند مرحّل بالفعل ولا يمكن استبداله.");
            var saved=new LedgerVoucher
            {
                Id=id,Day=new DateTime(voucher.Day).Date.Ticks,Memo=voucher.Memo.Trim(),
                Debit=voucher.Debit,Credit=voucher.Credit,Cents=voucher.Cents,UserId=_session.CurrentUser!.Id
            };
            db.Insert(saved);
            GeneralJournal.Read(db,DateTime.MinValue,DateTime.MaxValue);
            var audit=Audit("ترحيل سند اليومية",nameof(LedgerVoucher),0,null,saved);
            audit.EntityId=id;
            db.Insert(audit);
        });
        return id;
    }

    public async Task<List<AppUser>> GetUsersAsync()
    {
        EnsureAdmin();
        var db = await DbAsync();
        return await db.Table<AppUser>().Where(x => !x.IsDeleted).OrderBy(x => x.FullName).ToListAsync();
    }

    public async Task SaveUserAsync(UserEditModel model)
    {
        EnsureAdmin();
        if(!Enum.IsDefined(model.Role)) throw new InvalidOperationException("دور المستخدم غير صالح.");
        if(!string.IsNullOrWhiteSpace(model.Password) && model.Password.Trim().Length<8)
            throw new InvalidOperationException("كلمة المرور يجب ألا تقل عن 8 أحرف.");
        if (string.IsNullOrWhiteSpace(model.FullName) || string.IsNullOrWhiteSpace(model.Email))
            throw new InvalidOperationException("الاسم والبريد مطلوبان.");
        await WriteAsync(db =>
        {
            var email = model.Email.Trim().ToLowerInvariant();

            if (model.Id == 0)
            {
                if (string.IsNullOrWhiteSpace(model.Password) || model.Password.Length < 8)
                    throw new InvalidOperationException("كلمة المرور يجب ألا تقل عن 8 أحرف.");
                if (db.Table<AppUser>().Where(x => x.Email == email && !x.IsDeleted).Count() > 0)
                    throw new InvalidOperationException("البريد مستخدم مسبقًا.");
                var (hash, salt) = PasswordHasher.HashPassword(model.Password);
                var user = new AppUser
                {
                    FullName = model.FullName.Trim(), Email = email,
                    PasswordHash = hash, PasswordSalt = salt,
                    Role = model.Role, IsActive = model.IsActive
                };
                db.Insert(user);
                db.Insert(Audit("إنشاء مستخدم", nameof(AppUser), user.Id, null, new {user.Email,user.Role,user.IsActive}));
            }
            else
            {
                var user = db.Find<AppUser>(model.Id) ?? throw new InvalidOperationException("المستخدم غير موجود.");
                if (db.Table<AppUser>().Where(x => x.Id != user.Id && x.Email == email && !x.IsDeleted).Count() > 0)
                    throw new InvalidOperationException("البريد مستخدم مسبقًا.");
                if (_session.CurrentUser?.Id == user.Id && (!model.IsActive || user.Role!=model.Role))
                    throw new InvalidOperationException("لا يمكنك إيقاف حسابك الحالي أو تغيير دوره.");
                var removesAdministrator = user.Role == UserRole.Administrator &&
                    (model.Role != UserRole.Administrator || !model.IsActive);
                if (removesAdministrator)
                {
                    var otherAdmins = db.Table<AppUser>()
                        .Where(x => x.Id != user.Id && !x.IsDeleted && x.IsActive && x.Role == UserRole.Administrator)
                        .Count();
                    if (otherAdmins == 0) throw new InvalidOperationException("لا يمكن إيقاف أو تغيير دور آخر مدير نشط.");
                }
                var oldUser = new { user.Id, user.Email, user.Role, user.IsActive };
                user.FullName = model.FullName.Trim();
                user.Email = email;
                user.Role = model.Role;
                user.IsActive = model.IsActive;
                user.UpdatedAt = DateTime.Now;
                if (!string.IsNullOrWhiteSpace(model.Password))
                {
                    var (hash, salt) = PasswordHasher.HashPassword(model.Password);
                    user.PasswordHash = hash; user.PasswordSalt = salt;
                }
                db.Update(user);
                db.Insert(Audit("تعديل مستخدم", nameof(AppUser), user.Id, oldUser, new {user.Email,user.Role,user.IsActive}));
            }
        });
    }

    public async Task<List<AuditLog>> GetAuditLogsAsync(int take = 300)
    {
        EnsureAdmin();
        var db = await DbAsync();
        return await db.Table<AuditLog>().OrderByDescending(x => x.ActionDate).Take(take).ToListAsync();
    }

    public async Task<(SalesInvoice Invoice, Farm Farm, Customer? Customer, List<SalesInvoiceItem> Items,
        List<InvoiceExpense> Expenses, Dictionary<long,string> QatTypes, Dictionary<long,string> ExpenseTypes)>
        GetInvoiceDetailsAsync(long id)
    {
        var snapshot=await GetInvoiceReportDataAsync(id);
        return (snapshot.Invoice,snapshot.Farm,snapshot.Customer,snapshot.Items,snapshot.Expenses,snapshot.QatTypes,snapshot.ExpenseTypes);
    }

    public async Task<InvoiceReportData> GetInvoiceReportDataAsync(long id)
    {
        InvoiceReportData? result=null;
        await _db.ReadSnapshotAsync(db=>result=ReadInvoiceReportData(db,id));
        return result!;
    }

    private static InvoiceReportData ReadInvoiceReportData(SQLiteConnection db,long id)
    {
            var invoice=db.Find<SalesInvoice>(id) ?? throw new InvalidOperationException("الفاتورة غير موجودة.");
            var farm=db.Find<Farm>(invoice.FarmId) ?? new Farm{Name="غير معروف"};
            var customer=invoice.CustomerId.HasValue?db.Find<Customer>(invoice.CustomerId.Value):null;
            var items=db.Table<SalesInvoiceItem>().Where(x=>x.InvoiceId==id && !x.IsDeleted).OrderBy(x=>x.Id).ToList();
            var expenses=db.Table<InvoiceExpense>().Where(x=>x.InvoiceId==id && !x.IsDeleted).OrderBy(x=>x.Id).ToList();
            var qatTypes=db.Table<QatType>().ToList().ToDictionary(x=>x.Id,x=>x.Name);
            var expenseTypes=db.Table<DailyExpenseType>().ToList().ToDictionary(x=>x.Id,x=>x.Name);
            var receipts=db.Query<CustomerPayment>("SELECT * FROM CustomerPayments WHERE SalesInvoiceId=? AND IsDeleted=0 ORDER BY PaymentDate,Id",id);
            return new InvoiceReportData(invoice,farm,customer,items,expenses,qatTypes,expenseTypes,receipts);
    }
}
