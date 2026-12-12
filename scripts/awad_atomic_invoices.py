"""Keep invoice, line items, receipts and journal inputs atomic in SQLite."""
from pathlib import Path
import sys

root=Path(sys.argv[1])
p=root/"Services/QatFarmService.cs"
s=p.read_text(encoding="utf-8-sig")
def replace(a,b):
    global s
    if s.count(a)!=1: raise ValueError(f"Expected exactly one source anchor: {a[:100]}")
    s=s.replace(a,b,1)

replace('''        var db = await DbAsync();
        await db.InsertAsync(new AuditLog
        {
            UserId = _session.CurrentUser?.Id,''','''        var db = await DbAsync();
        await db.InsertAsync(MakeAudit(action, entity, id, oldValue, newValue));
    }

    private AuditLog MakeAudit(string action, string entity, long id, object? oldValue, object? newValue) =>
        new AuditLog
        {
            UserId = _session.CurrentUser?.Id,''')
replace('''            ActionDate = DateTime.Now
        });
    }''','''            ActionDate = DateTime.Now
        };''')
a=s.index("    public async Task AddCustomerPaymentAsync(")
b=s.index("    public async Task<List<Creditor>>",a)
s=s[:a]+'''    public async Task AddCustomerPaymentAsync(long customerId, long? invoiceId, decimal amount, PaymentMethod method, string? reference)
    {
        if (!_session.CanRecordPayments) throw new InvalidOperationException("تسجيل الدفعات متاح للمدير أو المحاسب.");
        if (amount <= 0 || decimal.Round(amount, 2) != amount) throw new InvalidOperationException("أدخل مبلغًا موجبًا بمنزلتين عشريتين.");
        if (!Enum.IsDefined(method) || method == PaymentMethod.Credit) throw new InvalidOperationException("اختر طريقة قبض فعلية.");
        var db = await DbAsync();
        await db.RunInTransactionAsync(tx =>
        {
            var customer = tx.Find<Customer>(customerId);
            if (customer is null || customer.IsDeleted) throw new InvalidOperationException("حساب العميل غير موجود.");
            var payment = new CustomerPayment
            {
                CustomerId = customerId, SalesInvoiceId = invoiceId, Amount = amount,
                PaymentMethod = method, ReferenceNumber = reference?.Trim(), PaymentDate = DateTime.Now
            };
            if (invoiceId.HasValue)
            {
                var invoice = tx.Find<SalesInvoice>(invoiceId.Value);
                if (invoice is null || invoice.IsDeleted || invoice.Status != InvoiceStatus.Posted || invoice.CustomerId != customerId)
                    throw new InvalidOperationException("لا توجد فاتورة معتمدة لهذا العميل بهذا الرقم.");
                if (amount > invoice.GrossAmount - invoice.AmountPaid)
                    throw new InvalidOperationException("الدفعة أكبر من المتبقي على الفاتورة.");
                invoice.AmountPaid += amount;
                invoice.AmountDue = invoice.GrossAmount - invoice.AmountPaid;
                invoice.PaymentStatus = invoice.AmountDue == 0 ? PaymentStatus.Paid : PaymentStatus.Partial;
                invoice.UpdatedAt = DateTime.Now;
                tx.Update(invoice);
            }
            tx.Insert(payment);
            tx.Insert(MakeAudit("تسجيل دفعة عميل", nameof(CustomerPayment), payment.Id, null, payment));
        });
    }

'''+s[b:]
a=s.index("    public async Task<long> SaveInvoiceAsync(")
b=s.index("    public async Task<List<InvoiceListRow>>",a)
pfx=s[:a]; f=s[a:b]; tail=s[b:]
s=f
replace("        if (model.ZakatPercent < 0m",'''        if (!_session.CanRecordPayments) throw new InvalidOperationException("حفظ الفواتير متاح للمدير أو المحاسب.");
        if (model.ZakatPercent < 0m''')
replace("x.UnitPrice <= 0))","x.UnitPrice <= 0 || decimal.Round(x.UnitPrice, 2) != x.UnitPrice))")
replace("if (model.AmountPaid < 0 || model.AmountPaid > model.GrossAmount)","if (model.AmountPaid < 0 || model.AmountPaid > model.GrossAmount || decimal.Round(model.AmountPaid, 2) != model.AmountPaid)")
replace("        var farm = await db.FindAsync<Farm>(model.FarmId);",'''        long savedId = 0;
        await db.RunInTransactionAsync(tx =>
        {
        var farm = tx.Find<Farm>(model.FarmId);''')
replace("(await db.Table<DailyExpenseType>().ToListAsync())","tx.Table<DailyExpenseType>()")
replace('''            invoice = new SalesInvoice { InvoiceNumber = $"INV-{DateTime.Now:yyyyMMdd-HHmmssfff}" };''','''            invoice = new SalesInvoice { InvoiceNumber = $"INV-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid().ToString("N")[..12]}" };''')
replace("invoice = await db.FindAsync<SalesInvoice>(model.Id)","invoice = tx.Find<SalesInvoice>(model.Id)")
replace("        var old = model.Id == 0 ? null : JsonSerializer.Serialize(invoice);",'''        if (model.CustomerId.HasValue && tx.Find<Customer>(model.CustomerId.Value) is not { IsDeleted: false })
            throw new InvalidOperationException("حساب العميل غير موجود.");
        if (model.Id != 0)
        {
            if (invoice.IsDeleted || invoice.Status != InvoiceStatus.Posted)
                throw new InvalidOperationException("لا يمكن تعديل فاتورة محذوفة أو ملغاة.");
            if (tx.Table<CustomerPayment>().Any(p => !p.IsDeleted && p.SalesInvoiceId == invoice.Id) &&
                (invoice.CustomerId != model.CustomerId || invoice.AmountPaid != model.AmountPaid || invoice.InvoiceDate.Date != model.InvoiceDate.Date))
                throw new InvalidOperationException("للفاتورة سندات قبض مسجلة. لا تغيّر العميل أو تاريخ البيع أو المقبوض من الفاتورة؛ أعد فتحها لتحديث الأرقام.");
            if (invoice.ZakatStatus == ZakatPaymentStatus.Paid && invoice.ZakatAmount != model.ZakatAmount)
                throw new InvalidOperationException("توجد دفعة زكاة مؤكدة لهذه الفاتورة. لا يمكن تغيير الزكاة من شاشة البيع.");
        }
        var old = model.Id == 0 ? null : JsonSerializer.Serialize(invoice);''')
replace("if (model.Id == 0) await db.InsertAsync(invoice); else await db.UpdateAsync(invoice);","if (model.Id == 0) tx.Insert(invoice); else tx.Update(invoice);")
s=s.replace("await db.Table<SalesInvoiceItem>()","tx.Table<SalesInvoiceItem>()").replace("await db.Table<InvoiceExpense>()","tx.Table<InvoiceExpense>()").replace(".ToListAsync();",".ToList();").replace("await db.DeleteAsync(x)","tx.Delete(x)").replace("await db.InsertAsync(new SalesInvoiceItem","tx.Insert(new SalesInvoiceItem").replace("await db.InsertAsync(new InvoiceExpense","tx.Insert(new InvoiceExpense")
replace('''        await AuditAsync(model.Id == 0 ? "إنشاء فاتورة" : "تعديل فاتورة",
            nameof(SalesInvoice), invoice.Id, old, invoice);
        return invoice.Id;''','''        tx.Insert(MakeAudit(model.Id == 0 ? "إنشاء فاتورة" : "تعديل فاتورة",
            nameof(SalesInvoice), invoice.Id, old, invoice));
        savedId = invoice.Id;
        });
        return savedId;''')
# Indent the old body consistently inside the transaction delegate.
first=s.index("        var farm = tx.Find")
last=s.index("        });",first)
# Use the closing marker after savedId rather than a nested object initializer.
last=s.index("        });",s.index("        savedId = invoice.Id;",first))
s=s[:first]+''.join('    '+line if line.strip() else line for line in s[first:last].splitlines(keepends=True))+s[last:]
p.write_text(pfx+s+tail,encoding="utf-8")

