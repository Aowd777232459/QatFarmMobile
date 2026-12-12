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

    private static bool ValidMoney(decimal amount) => amount>=0 && amount<=9999999999999m && decimal.Round(amount,2)==amount;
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

    public async Task SaveFarmAsync(Farm model)
    {
        if (string.IsNullOrWhiteSpace(model.Name)) throw new InvalidOperationException("اسم المزرعة مطلوب.");
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
        {
            if (model.Id == 0)
            {
                model.Name = model.Name.Trim();
                db.Insert(model);
                db.Insert(Audit("إضافة", nameof(Farm), model.Id, null, model));
            }
            else
            {
                EnsureAdmin();
                var old = db.Find<Farm>(model.Id) ?? throw new InvalidOperationException("المزرعة غير موجودة.");
                model.CreatedAt = old.CreatedAt;
                model.UpdatedAt = DateTime.Now;
                db.Update(model);
                db.Insert(Audit("تعديل", nameof(Farm), model.Id, old, model));
            }
        });
    }

    public async Task DeleteFarmAsync(long id)
    {
        EnsureAdmin();
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
        var db = await DbAsync();
        var customers = await db.Table<Customer>().Where(x => !x.IsDeleted).OrderBy(x => x.Name).ToListAsync();
        var invoices = await db.Table<SalesInvoice>().Where(x => !x.IsDeleted && x.Status == InvoiceStatus.Posted).ToListAsync();
        var payments = await db.Table<CustomerPayment>().Where(x => !x.IsDeleted).ToListAsync();
        return customers.Select(c => new CustomerBalanceRow
        {
            Customer = c,
            Invoiced = invoices.Where(i => i.CustomerId == c.Id).Sum(i => i.GrossAmount),
            Paid = invoices.Where(i => i.CustomerId == c.Id).Sum(i => i.AmountPaid)
                   + payments.Where(p => p.CustomerId == c.Id && p.SalesInvoiceId == null).Sum(p => p.Amount)
        }).ToList();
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
        if(!ValidMoney(Math.Abs(model.OpeningBalance)) || !ValidMoney(model.CreditLimit))
            throw new InvalidOperationException("راجع الرصيد وحد الائتمان، يسمح بمنزلتين عشريتين.");
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
        {
            if (model.Id == 0)
            {
                model.Name = model.Name.Trim();
                db.Insert(model);
                db.Insert(Audit("إضافة", nameof(Customer), model.Id, null, model));
            }
            else
            {
                EnsureAdmin();
                var old = db.Find<Customer>(model.Id) ?? throw new InvalidOperationException("العميل غير موجود.");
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
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
        {
            if (model.Id == 0)
            {
                model.Name = model.Name.Trim();
                db.Insert(model);
                db.Insert(Audit("إضافة", nameof(Creditor), model.Id, null, model));
            }
            else
            {
                EnsureAdmin();
                var old = db.Find<Creditor>(model.Id) ?? throw new InvalidOperationException("الدائن غير موجود.");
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
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
            model.ReceiptNumber = $"CE-{DateTime.Now:yyyyMMddHHmmss}";

        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
        {
            if(!ValidMoney(model.Amount)||!ValidMoney(model.PaidAmount) || db.Find<Farm>(model.FarmId) is not {IsDeleted:false}
               || db.Find<CultivationExpenseType>(model.ExpenseTypeId) is not {IsDeleted:false}
               || (model.CreditorId is long creditor && db.Find<Creditor>(creditor) is not {IsDeleted:false}))
                throw new InvalidOperationException("راجع المزرعة ونوع المصروف والدائن ودقة المبلغ.");
            if (model.Id == 0)
            {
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
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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

        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
        var db = await DbAsync();
        var invoice = await db.FindAsync<SalesInvoice>(id)
            ?? throw new InvalidOperationException("الفاتورة غير موجودة.");
        var items = await db.Table<SalesInvoiceItem>().Where(x => x.InvoiceId == id && !x.IsDeleted).ToListAsync();
        var expenses = await db.Table<InvoiceExpense>().Where(x => x.InvoiceId == id && !x.IsDeleted).ToListAsync();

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

    public async Task<long> SaveInvoiceAsync(InvoiceEditorModel model)
    {
        if (model.ZakatPercent < 0m || model.ZakatPercent > 100m) throw new InvalidOperationException("نسبة الزكاة يجب أن تكون بين صفر ومائة.");
        if (model.FarmId <= 0) throw new InvalidOperationException("اختر المزرعة.");
        if (model.Items.Count == 0 || model.Items.Any(x => x.QatTypeId <= 0 || x.Quantity <= 0 || x.UnitPrice <= 0))
            throw new InvalidOperationException("أدخل صنفًا واحدًا صحيحًا على الأقل.");
        if (model.Expenses.Any(x => x.ExpenseTypeId <= 0 || x.Amount <= 0 || decimal.Round(x.Amount, 2) != x.Amount))
            throw new InvalidOperationException("حدد نوع كل مصروف وأدخل مبلغًا موجبًا بمنزلتين عشريتين أو احذف السطر غير المستخدم.");
        if (model.AmountPaid < 0 || model.AmountPaid > model.GrossAmount)
            throw new InvalidOperationException("المبلغ المدفوع غير صحيح.");

        long savedId=0;
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
        {
            if(!ValidMoney(model.GrossAmount)||!ValidMoney(model.AmountPaid)||!ValidMoney(model.TotalExpenses) ||
               model.Items.Any(x=>!ValidMoney(x.UnitPrice) || db.Find<QatType>(x.QatTypeId) is not {IsDeleted:false}) ||
               model.PaymentDueDate?.Date < model.InvoiceDate.Date || !Enum.IsDefined(model.PaymentMethod) ||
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
            var allowedExpenseIds = (db.Table<DailyExpenseType>().ToList()).Select(x=>x.Id).ToHashSet();
            if (model.Expenses.Any(x=>!allowedExpenseIds.Contains(x.ExpenseTypeId)))
                throw new InvalidOperationException("نوع المصروف غير موجود.");
            SalesInvoice invoice;
            if (model.Id == 0)
                invoice = new SalesInvoice { InvoiceNumber = $"INV-{DateTime.Now:yyyyMMdd-HHmmssfff}" };
            else
            {
                EnsureAdmin();
                invoice = db.Find<SalesInvoice>(model.Id)
                    ?? throw new InvalidOperationException("الفاتورة غير موجودة.");
            }

            if(model.Id!=0) CheckEditable(db,invoice);
            if (model.Id != 0 && invoice.FarmId != model.FarmId)
                throw new InvalidOperationException("لا يمكن نقل فاتورة محفوظة إلى مزرعة أخرى.");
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
        var db = await DbAsync();
        var from = new DateTime(year, 1, 1);
        var to = from.AddYears(1);
        var rows = await db.Table<SalesInvoice>()
            .Where(x => !x.IsDeleted && x.InvoiceDate >= from && x.InvoiceDate < to)
            .OrderByDescending(x => x.InvoiceDate).ToListAsync();
        if (farmId.HasValue && farmId > 0) rows = rows.Where(x => x.FarmId == farmId).ToList();

        var farms = (await GetFarmsAsync()).ToDictionary(x => x.Id, x => x.Name);
        var customers = (await GetCustomerLookupsAsync()).ToDictionary(x => x.Id, x => x.Name);
        return rows.Select(x => new InvoiceListRow
        {
            Invoice = x,
            FarmName = farms.GetValueOrDefault(x.FarmId, "غير معروف"),
            CustomerName = x.CustomerId.HasValue
                ? customers.GetValueOrDefault(x.CustomerId.Value, x.BuyerName ?? "نقدي")
                : x.BuyerName ?? "نقدي"
        }).ToList();
    }

    public async Task CancelInvoiceAsync(long id)
    {
        EnsureAdmin();
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
        var db = await DbAsync();
        var today = DateTime.Today;
        var from = new DateTime(today.Year, 1, 1);
        var to = from.AddYears(1);
        // Load the small local tables first, then filter in memory. This avoids
        // provider-specific expression translation failures on some Android devices.
        var invoiceRows = await db.Table<SalesInvoice>().ToListAsync();
        var cultivationRows = await db.Table<CultivationExpense>().ToListAsync();

        var invoices = invoiceRows.Where(x => !x.IsDeleted &&
            x.Status == InvoiceStatus.Posted &&
            x.InvoiceDate >= from && x.InvoiceDate < to).ToList();
        var cultivation = cultivationRows.Where(x => !x.IsDeleted &&
            x.ExpenseDate >= from && x.ExpenseDate < to).ToList();

        return new DashboardSummary
        {
            SalesToday = invoices.Where(x => x.InvoiceDate.Date == today).Sum(x => x.GrossAmount),
            SalesYear = invoices.Sum(x => x.GrossAmount),
            NetYear = invoices.Sum(x => x.NetAmount) - cultivation.Sum(x => x.Amount),
            CustomerDebts = (await GetCustomersAsync()).Sum(x=>Math.Max(0,x.Balance)) +
                invoiceRows.Where(i=>!i.IsDeleted && i.Status==InvoiceStatus.Posted && i.CustomerId==null).Sum(i=>i.AmountDue),
            CultivationDebts = cultivationRows.Where(x=>!x.IsDeleted).Sum(x => Math.Max(0, x.Amount - x.PaidAmount)),
            PendingZakat = invoiceRows.Where(x => !x.IsDeleted && x.Status==InvoiceStatus.Posted && x.ZakatStatus == ZakatPaymentStatus.Pending).Sum(x => x.ZakatAmount),
            InvoiceCountYear = invoices.Count,
            OverdueDebtCount = cultivationRows.Count(x => !x.IsDeleted && x.Amount > x.PaidAmount &&
                x.DueDate.HasValue && x.DueDate.Value.Date < today)
        };
    }

    public async Task<AnalyticalCollectionReport> CollectionsAsync(long farmId,DateTime from,DateTime to)
    {
        var db=await DbAsync();
        AnalyticalCollectionReport? report=null;
        await db.RunInTransactionAsync(c=>{
            var invoices=c.Table<SalesInvoice>().Where(x=>x.FarmId==farmId).ToList();
            var receipts=c.Query<CustomerPayment>("SELECT p.* FROM CustomerPayments p JOIN SalesInvoices i ON p.SalesInvoiceId=i.Id WHERE i.FarmId=?",farmId);
            report=AnalyticalCollections.Build(invoices,receipts,farmId,from,to);
        });
        return report!;
    }

    public async Task<AnnualFinanceSummary> GetAnnualFinanceSummaryAsync(long farmId, int year)
    {
        var db = await DbAsync();
        var farm = await db.FindAsync<Farm>(farmId) ?? throw new InvalidOperationException("المزرعة غير موجودة.");
        var from = new DateTime(year, 1, 1);
        var to = from.AddYears(1);
        var invoices = await db.Table<SalesInvoice>()
            .Where(x => !x.IsDeleted && x.Status == InvoiceStatus.Posted && x.FarmId == farmId &&
                        x.InvoiceDate >= from && x.InvoiceDate < to).ToListAsync();
        var cultivation = await db.Table<CultivationExpense>()
            .Where(x => !x.IsDeleted && x.FarmId == farmId &&
                        x.ExpenseDate >= from && x.ExpenseDate < to).ToListAsync();

        var gross = invoices.Sum(x => x.GrossAmount);
        var collected = invoices.Sum(x => x.AmountPaid);
        var dated = await CollectionsAsync(farmId,from,to.AddDays(-1));
        var invoiceExpenses = invoices.Sum(x => x.TotalExpenses);
        var zakat = invoices.Sum(x => x.ZakatAmount);
        var cultivationTotal = cultivation.Sum(x => x.Amount);
        var cultivationDebt = cultivation.Sum(x => Math.Max(0, x.Amount - x.PaidAmount));
        var accounting = gross - invoiceExpenses - zakat - cultivationTotal;
        var cashAvailable = collected - invoices.Sum(x => x.ZakatStatus == ZakatPaymentStatus.Paid ? x.ZakatAmount : 0)
            - cultivation.Sum(x => x.PaidAmount) - invoiceExpenses;
        var policy=await db.FindAsync<FarmSettlementPolicy>(farmId);
        var distributable=0m;
        if(policy!=null)
        {
            var history=await db.Table<SalesInvoice>().Where(i=>i.FarmId==farmId && i.InvoiceDate<to).ToListAsync();
            var costs=await db.Table<CultivationExpense>().Where(c=>c.FarmId==farmId && c.ExpenseDate<to).ToListAsync();
            distributable=FarmSettlement.Calculate(history,costs,policy)
                .Where(x=>x.Invoice.InvoiceDate>=from).Sum(x=>x.Distributable);
        }
        var reservedZakat = invoices.Where(x=>x.ZakatStatus==ZakatPaymentStatus.Pending).Sum(x=>x.ZakatAmount);
        var safe = Math.Max(0, Math.Min(distributable, cashAvailable - cultivationDebt - reservedZakat));

        return new AnnualFinanceSummary
        {
            FarmName = farm.Name, Year = year, GrossSales = gross, CollectedSales = collected,
            CollectedDuringYear = dated.Total, CollectionIssues = dated.UnreconciledInvoices,
            InvoiceExpenses = invoiceExpenses, Zakat = zakat, CultivationExpenses = cultivationTotal,
            CultivationDebtOutstanding = cultivationDebt, AccountingProfit = accounting,
            SafeDistributableProfit = safe
        };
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
        if(!string.IsNullOrWhiteSpace(model.Password) && model.Password.Trim().Length<8)
            throw new InvalidOperationException("كلمة المرور يجب ألا تقل عن 8 أحرف.");
        if (string.IsNullOrWhiteSpace(model.FullName) || string.IsNullOrWhiteSpace(model.Email))
            throw new InvalidOperationException("الاسم والبريد مطلوبان.");
        var connection = await DbAsync();
        await connection.RunInTransactionAsync(db =>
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
        var db = await DbAsync();
        var invoice = await db.FindAsync<SalesInvoice>(id) ?? throw new InvalidOperationException("الفاتورة غير موجودة.");
        var farm = await db.FindAsync<Farm>(invoice.FarmId) ?? new Farm { Name = "غير معروف" };
        var customer = invoice.CustomerId.HasValue ? await db.FindAsync<Customer>(invoice.CustomerId.Value) : null;
        var items = await db.Table<SalesInvoiceItem>().Where(x => x.InvoiceId == id && !x.IsDeleted).ToListAsync();
        var expenses = await db.Table<InvoiceExpense>().Where(x => x.InvoiceId == id && !x.IsDeleted).ToListAsync();
        var qatTypes = (await db.Table<QatType>().ToListAsync()).ToDictionary(x => x.Id, x => x.Name);
        var expenseTypes = (await db.Table<DailyExpenseType>().ToListAsync()).ToDictionary(x => x.Id, x => x.Name);
        return (invoice, farm, customer, items, expenses, qatTypes, expenseTypes);
    }
}
