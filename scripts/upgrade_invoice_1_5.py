"""Apply source changes to the versioned mobile source archive before building."""
import re
import sys
from pathlib import Path

root = Path(sys.argv[1])

def edit(path, fn):
    f = root / path
    f.write_text(fn(f.read_text(encoding="utf-8-sig")), encoding="utf-8")

def replace(s, old, new):
    if old not in s:
        raise ValueError("Missing source anchor: " + old[:100])
    return s.replace(old, new, 1)

def domain(s):
    return replace(s, "public decimal ZakatPercent { get; set; } = 5m;",
        "public decimal ZakatPercent { get; set; } = 5m;\n    public bool ZakatAfterExpenses { get; set; }")
edit("Models/DomainModels.cs", domain)

def model(s):
    s = domain(s)
    return replace(s, "Math.Round(GrossAmount * ZakatPercent / 100m, 2)",
        "QatFarm.Mobile.Services.ArabicNumbers.Zakat(GrossAmount, TotalExpenses, ZakatPercent, ZakatAfterExpenses)")
edit("Models/ViewModels.cs", model)

def service(s):
    s = replace(s, "ZakatPercent = invoice.ZakatPercent, AmountPaid", "ZakatPercent = invoice.ZakatPercent, ZakatAfterExpenses = invoice.ZakatAfterExpenses, AmountPaid")
    s = replace(s, "invoice.ZakatPercent = model.ZakatPercent;", "invoice.ZakatPercent = model.ZakatPercent;\n        invoice.ZakatAfterExpenses = model.ZakatAfterExpenses;")
    s = replace(s, 'if (model.FarmId <= 0) throw new InvalidOperationException("اختر المزرعة.");',
        'if (model.ZakatPercent < 0m || model.ZakatPercent > 100m) throw new InvalidOperationException("نسبة الزكاة يجب أن تكون بين صفر ومائة.");\n        if (model.FarmId <= 0) throw new InvalidOperationException("اختر المزرعة.");')
    return replace(s, "model.Id == 0 || (invoice.ZakatStatus == ZakatPaymentStatus.Paid && previousZakatAmount != model.ZakatAmount)",
        "model.Id == 0 || previousZakatAmount != model.ZakatAmount")
edit("Services/QatFarmService.cs", service)

def invoice(s):
    s = replace(s, '<div class="invoice-master-grid">',
        '''<div class="invoice-master-grid">
                <div class="field-block span-2">
                    <label>طريقة احتساب الزكاة قبل اعتماد البيع</label>
                    <InputSelect class="form-control" @bind-Value="model.ZakatAfterExpenses">
                        <option value="false">قبل خصم المصروفات — من إجمالي البيع</option>
                        <option value="true">بعد خصم المصروفات — من صافي البيع قبل الزكاة</option>
                    </InputSelect>
                    <small class="number-spelling">وعاء الزكاة: @ArabicNumbers.Money(ArabicNumbers.ZakatBase(model.GrossAmount, model.TotalExpenses, model.ZakatAfterExpenses))</small>
                </div>''')
    s = replace(s, '<span>الزكاة</span>', '<span>الزكاة (@ArabicNumbers.BasisLabel(model.ZakatAfterExpenses))</span>')
    return s
edit("Components/Pages/InvoiceEdit.razor", invoice)

def reports(s):
    s = replace(s, '<button class="btn primary" @onclick="InvoicesPdfAsync">PDF الفواتير السنوية</button>',
        '<button class="btn primary" @onclick="InvoicesPdfAsync">طباعة جميع الفواتير بالتفصيل (PDF)</button>')
    s = replace(s, 'private AnnualFinanceSummary? summary;', 'private List<InvoiceListRow> invoices=[];\n private AnnualFinanceSummary? summary;')
    s = replace(s, 'summary=await Service.GetAnnualFinanceSummaryAsync(farmId,year);message=null;',
        'summary=await Service.GetAnnualFinanceSummaryAsync(farmId,year);invoices=await Service.GetInvoicesAsync(farmId,year);message=null;')
    s = replace(s, 'private async Task ShowAsync(){try{', 'private async Task ShowAsync(){summary=null;invoices=[];try{')
    s = replace(s, '\n}\n@code {', '''
 <h2>الفواتير التفصيلية — @summary.FarmName / @summary.Year</h2>
 <p>عدد الفواتير: @ArabicNumbers.Count(invoices.Count)</p>
 @foreach(var row in invoices)
 {
  <article class="data-card">
   <div><strong>@row.Invoice.InvoiceNumber</strong><div>@row.CustomerName · @row.Invoice.InvoiceDate.ToString("yyyy/MM/dd")</div>
   @if(row.Invoice.Status==InvoiceStatus.Cancelled){<span class="badge danger">ملغاة</span>}
   <div>الإجمالي: @ArabicNumbers.Money(row.Invoice.GrossAmount)</div>
   <div>المدفوع: @ArabicNumbers.Money(row.Invoice.AmountPaid)</div>
   <div>المتبقي: @ArabicNumbers.Money(row.Invoice.AmountDue)</div></div>
   <button class="btn" @onclick="() => PrintInvoiceAsync(row.Invoice.Id)">طباعة الفاتورة بالتفصيل</button>
  </article>
 }
 @if(invoices.Count==0){<p>لا توجد فواتير لهذه الفترة.</p>}
}
@code {''')
    s = replace(s, 'private async Task InvoicesPdfAsync()', '''private async Task PrintInvoiceAsync(long id){try{var path=await Pdf.CreateInvoicePdfAsync(id);await Pdf.SharePdfAsync(path,"مشاركة الفاتورة");message=null;}catch(Exception ex){message=ex.Message;}}
 private async Task InvoicesPdfAsync()''')
    return s
edit("Components/Pages/Reports.razor", reports)

# Numeric display expressions (amounts and quantities, not IDs, years or dates).
pattern = re.compile(r'(?<![\w.])([A-Za-z_]\w*(?:\[[^\]\n]+\]|\.[A-Za-z_]\w*)*)\.ToString\("N([02])"\)')
inputs = re.compile(r'(<InputNumber\b[^>]*@bind-Value="([^"]+)"[^>]*/>)')
plain_counts = re.compile(r'@([A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*\.(?:InvoiceCountYear|OverdueDebtCount|Count|Quantity))(?=[<\s])')

def display(s):
    markup, sep, code = s.partition("@code {")
    markup = pattern.sub(lambda m: "ArabicNumbers."+("Money" if m[2]=="2" else "Count")+"("+m[1]+")", markup)
    markup = plain_counts.sub(lambda m: "@ArabicNumbers.Count("+m[1]+")", markup)
    def preview(m):
        expr=m[2]
        leaf=expr.rsplit(".",1)[-1]
        kind = "Percent" if leaf=="ZakatPercent" else "Count" if leaf=="Quantity" else "Money" if re.search(r'amount|price|balance|creditlimit|^paid$|^payment$',leaf,re.I) else None
        if kind:
            return m[1]+'<small class="number-spelling" dir="rtl">@ArabicNumbers.'+kind+'('+expr+')</small>'
        return m[1]
    markup=inputs.sub(preview,markup)
    return markup+sep+code
for f in (root/"Components/Pages").glob("*.razor"):
    if f.name!="Accounting.razor":
        f.write_text(display(f.read_text(encoding="utf-8-sig")),encoding="utf-8")

def accounting(s):
    s = replace(s, '(cents/100m).ToString("N2")', 'ArabicNumbers.Money(cents/100m)')
    s = replace(s, '@entries.Count', '@ArabicNumbers.Count(entries.Count)')
    s = replace(s, '@bind="amount" />', '@bind="amount" /><small class="number-spelling">@ArabicNumbers.Money(amount)</small>')
    return s
edit("Components/Pages/Accounting.razor", accounting)

def pdf(s):
    # Shared writer is used for both single invoices and annual invoice reports.
    s = replace(s, 'private readonly string _header;', 'private string _header;')
    s = replace(s, 'private readonly string _subHeader;', 'private string _subHeader;')
    s = replace(s, 'public void PageBreak() => NewPage();',
        'public void PageBreak(string header, string subHeader) { _header=header; _subHeader=subHeader; NewPage(); }')
    s = replace(s, '''            writer.PageBreak();
            var details = await _service.GetInvoiceDetailsAsync(row.Invoice.Id);''',
        '''            var details = await _service.GetInvoiceDetailsAsync(row.Invoice.Id);
            writer.PageBreak("فاتورة بيع", details.Farm.Name);''')
    s = replace(s, 'writer.KeyValue("التاريخ", details.Invoice.InvoiceDate.ToString("yyyy/MM/dd"));',
        '''writer.KeyValue("التاريخ", details.Invoice.InvoiceDate.ToString("yyyy/MM/dd"));
        writer.KeyValue("تاريخ الاستحقاق", details.Invoice.PaymentDueDate?.ToString("yyyy/MM/dd") ?? "-");
        writer.KeyValue("اسم المشتري", details.Invoice.BuyerName ?? "-");
        writer.KeyValue("هاتف المشتري", details.Invoice.BuyerPhone ?? "-");
        writer.KeyValue("حالة الدفع", details.Invoice.PaymentStatus == PaymentStatus.Paid ? "مدفوعة" : details.Invoice.PaymentStatus == PaymentStatus.Partial ? "جزئية" : "غير مدفوعة");''')
    s = replace(s, 'writer.KeyValue("الزكاة", details.Invoice.ZakatAmount.ToString("N2"));',
        '''writer.Paragraph("طريقة احتساب الزكاة: " + ArabicNumbers.BasisLabel(details.Invoice.ZakatAfterExpenses));
        writer.Paragraph("نسبة الزكاة: " + ArabicNumbers.Percent(details.Invoice.ZakatPercent));
        writer.NumberValue("وعاء الزكاة", ArabicNumbers.ZakatBase(details.Invoice.GrossAmount, details.Invoice.TotalExpenses, details.Invoice.ZakatAfterExpenses));
        writer.KeyValue("الزكاة", details.Invoice.ZakatAmount.ToString("N2"));''')
    s = replace(s, 'writer.KeyValue("حالة الزكاة", ZakatStatusText(details.Invoice.ZakatStatus));',
        '''writer.KeyValue("حالة الزكاة", ZakatStatusText(details.Invoice.ZakatStatus));
        if(details.Invoice.ZakatPaidAt.HasValue) writer.KeyValue("تاريخ سداد الزكاة", details.Invoice.ZakatPaidAt.Value.ToString("yyyy/MM/dd"));
        if(!string.IsNullOrWhiteSpace(details.Invoice.ZakatPaymentReference)) writer.Paragraph("مرجع سداد الزكاة: "+details.Invoice.ZakatPaymentReference);''')
    s = replace(s, '''        foreach (var item in details.Items)
            writer.TableRow(details.QatTypes.GetValueOrDefault(item.QatTypeId, "غير معروف"),
                item.Quantity.ToString("N0"), item.UnitPrice.ToString("N2"), item.TotalPrice.ToString("N2"));''',
        '''        foreach (var item in details.Items)
        {
            var itemName=details.QatTypes.GetValueOrDefault(item.QatTypeId, "غير معروف");
            writer.TableRow(itemName, item.Quantity.ToString("N0"), item.UnitPrice.ToString("N2"), item.TotalPrice.ToString("N2"));
            writer.Paragraph("الصنف: "+itemName);
            writer.Paragraph("الكمية: "+ArabicNumbers.Count(item.Quantity));
            writer.Paragraph("سعر الوحدة: "+ArabicNumbers.Money(item.UnitPrice));
            writer.Paragraph("الإجمالي: "+ArabicNumbers.Money(item.TotalPrice));
        }''')
    s = replace(s, '''            foreach (var expense in details.Expenses)
                writer.TableRow(details.ExpenseTypes.GetValueOrDefault(expense.ExpenseTypeId, "غير معروف"),
                    expense.Amount.ToString("N2"), expense.Notes ?? "-", "");''',
        '''            foreach (var expense in details.Expenses)
            {
                var expenseName=details.ExpenseTypes.GetValueOrDefault(expense.ExpenseTypeId, "غير معروف");
                writer.TableRow(expenseName, expense.Amount.ToString("N2"), expense.Notes ?? "-", "");
                writer.Paragraph("المصروف: "+expenseName+" — "+ArabicNumbers.Money(expense.Amount));
                if(!string.IsNullOrWhiteSpace(expense.Notes)) writer.Paragraph("البيان: "+expense.Notes);
            }''')
    s = replace(s, 'row.Expense.PaidAmount.ToString("N2"), row.Outstanding.ToString("N2"));',
        '''row.Expense.PaidAmount.ToString("N2"), row.Outstanding.ToString("N2"));
            writer.Paragraph("الإجمالي: "+ArabicNumbers.Money(row.Expense.Amount));
            writer.Paragraph("المدفوع: "+ArabicNumbers.Money(row.Expense.PaidAmount));
            writer.Paragraph("المتبقي: "+ArabicNumbers.Money(row.Outstanding));''')
    s = replace(s, 'writer.SmallText($"دفعة {payment.PaymentDate:yyyy/MM/dd}: {payment.Amount:N2}', 'writer.Paragraph($"دفعة {payment.PaymentDate:yyyy/MM/dd}: {ArabicNumbers.Money(payment.Amount)}')
    s = re.sub(r'writer\.KeyValue\(("[^"]+"), (.+?)\.ToString\("N([02])"\)\);',
        lambda m:'writer.NumberValue('+m[1]+', '+m[2]+(', true' if m[3]=='0' else '')+');',s)
    s = replace(s, 'public void Paragraph(string text)', '''public void NumberValue(string label, decimal value, bool count=false)
        {
            KeyValue(label, value.ToString(count?"N0":"N2"));
            Paragraph(count?ArabicNumbers.Words(value):ArabicNumbers.MoneyWords(value));
        }

        public void Paragraph(string text)''')
    # Use measured width, not a fixed character count, for long amounts and notes.
    s = replace(s, 'foreach (var line in Wrap(text, 75))',
        '''_paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Normal));
            _paint.TextSize = 10;
            foreach (var line in Wrap(text, 75))''')
    return s
edit("Services/MobilePdfService.cs", pdf)

css = root / "wwwroot/css/app.css"
with css.open("a",encoding="utf-8") as f:
    f.write("\n.number-spelling{display:block;white-space:normal;overflow-wrap:anywhere;font-size:.8rem;line-height:1.65;margin-top:4px;color:inherit;opacity:.85}\n.stat-card strong,.invoice-register-values strong,.summary-line strong,.summary-due strong,.line-total,.table-footer-total strong{white-space:normal;overflow-wrap:anywhere;line-height:1.55;min-width:0}\n")
print("Arabic amounts, zakat basis and full invoice printing applied.")
