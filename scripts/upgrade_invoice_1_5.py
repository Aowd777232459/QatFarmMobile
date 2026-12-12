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
        }
        writer.NumberValue("إجمالي عدد الحبات", details.Items.Sum(item=>(decimal)item.Quantity), true);''')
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
    # Use Android's Unicode bidi and shaping for ordinary invoices and reports, too.
    s = replace(s, 'private void NewPage()', r'''private static string Isolate(string text)
        {
            var value=new string(text.Where(c=>c is not ('\u061c' or '\u200e' or '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')).ToArray());
            return value.Length>0 && !value.Any(c=>c is >= '\u0600' and <= '\u08ff') ? "\u2066"+value+"\u2069" : value;
        }

        private void BidiLine(string text,float x,float top,int width,float size,AndroidColor color,bool bold=false,bool center=false)
        {
            if(string.IsNullOrEmpty(text))return;
            using var type=new Android.Text.TextPaint(AndroidPaintFlags.AntiAlias) { Color=color, TextSize=size };
            using var font=AndroidTypeface.Create("sans-serif",bold?AndroidTypefaceStyle.Bold:AndroidTypefaceStyle.Normal);
            type.SetTypeface(font);
            var value=Isolate(text);
            using var builder=Android.Text.StaticLayout.Builder.Obtain(value,0,value.Length,type,width);
            using var layout=builder.SetTextDirection(Android.Text.TextDirectionHeuristics.Rtl!)
                .SetAlignment(center?Android.Text.Layout.Alignment.AlignCenter:Android.Text.Layout.Alignment.AlignNormal)
                .SetIncludePad(false).SetMaxLines(1).SetEllipsize(Android.Text.TextUtils.TruncateAt.End).Build();
            _canvas!.Save();_canvas.Translate(x,top);layout.Draw(_canvas);_canvas.Restore();
        }

        private void NewPage()''')
    s = replace(s, '_canvas.DrawText(_header, Right, 35, _paint);',
        'BidiLine(_header, Left+120, 20, (int)(Right-Left-120), 16, AndroidColor.Rgb(32,34,37), true);')
    s = replace(s, '_canvas.DrawText(_subHeader, Right, 53, _paint);',
        'BidiLine(_subHeader, Left+120, 41, (int)(Right-Left-120), 10, AndroidColor.DarkGray);')
    s = replace(s, '_canvas.DrawText($"صفحة {_pageNumber}", Left, 35, _paint);',
        '''BidiLine("عواد سوفت",Left,19,100,11,AndroidColor.Rgb(32,34,37),true);
            BidiLine("AWAD SOFT",Left,34,100,8,AndroidColor.DarkGray);
            BidiLine($"صفحة {_pageNumber}",Left,47,100,8,AndroidColor.DarkGray);
            _paint.Color=AndroidColor.Rgb(190,151,78);
            _canvas.DrawLine(Left,65,Right,65,_paint);''')
    s = replace(s, '_canvas!.DrawText(text, Width / 2f, _y + 25, _paint);',
        'BidiLine(text,Left,_y+5,(int)(Right-Left),20,AndroidColor.Rgb(32,34,37),true,true);')
    s = replace(s, '_canvas!.DrawText(text, Right, _y + 20, _paint);',
        'BidiLine(text,Left,_y+5,(int)(Right-Left),14,AndroidColor.Rgb(32,34,37),true);')
    block_start = s.index('        public void KeyValue(string label, string value)')
    block_end = s.index('        public void NumberValue', block_start)
    s = s[:block_start]+'''        public void KeyValue(string label, string value)
        {
            Paragraph(label+" : "+Isolate(value));
        }

'''+s[block_end:]
    block_start = s.index('        public void Paragraph(string text)')
    block_end = s.index('        public void TableHeader', block_start)
    s = s[:block_start]+'''        public void Paragraph(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            using var type=new Android.Text.TextPaint(AndroidPaintFlags.AntiAlias) { Color=AndroidColor.Black, TextSize=10 };
            using var font=AndroidTypeface.Create("sans-serif",AndroidTypefaceStyle.Normal);
            type.SetTypeface(font);
            using var builder=Android.Text.StaticLayout.Builder.Obtain(text,0,text.Length,type,(int)(Right-Left));
            using var layout=builder.SetTextDirection(Android.Text.TextDirectionHeuristics.Rtl!).SetIncludePad(false)
                .SetAlignment(Android.Text.Layout.Alignment.AlignNormal).SetLineSpacing(3,1).Build();
            for(var i=0;i<layout.LineCount;){
                var top=layout.GetLineTop(i);
                var next=i;
                while(next<layout.LineCount && _y+layout.GetLineTop(next+1)-top<=Bottom)next++;
                if(next==i){NewPage();continue;}
                var height=layout.GetLineTop(next)-top;
                _canvas!.Save();_canvas.ClipRect(Left,_y,Right,_y+height);
                _canvas.Translate(Left,_y-top);layout.Draw(_canvas);_canvas.Restore();
                i=next;_y+=height;
                if(i<layout.LineCount)NewPage();
            }
            _y+=4;
        }

'''+s[block_end:]
    s = replace(s, '_paint.Color = AndroidColor.Rgb(216, 243, 220);',
        '_paint.Color = AndroidColor.Rgb(244, 232, 204);')
    s = replace(s, 'DrawTableText(Trim(c1, 28), Trim(c2, 16), Trim(c3, 20), Trim(c4, 16), false);',
        'DrawTableText(c1,c2,c3,c4,false);')
    a = s.index('            var xs = new[]')
    b = s.index('        public void Space', a)
    s = s[:a]+'''            var values=new[]{c1,c2,c3,c4};
            var edges=new[]{Right,425f,292f,159f,Left};
            for(var i=0;i<values.Length;i++)
                BidiLine(values[i],edges[i+1]+5,_y+8,(int)(edges[i]-edges[i+1]-10),9,AndroidColor.Black,bold);
        }

        public void SmallText(string text) => Paragraph(text);

'''+s[b:]
    return s
edit("Services/MobilePdfService.cs", pdf)

css = root / "wwwroot/css/app.css"
with css.open("a",encoding="utf-8") as f:
    f.write("\n.number-spelling{display:block;white-space:normal;overflow-wrap:anywhere;font-size:.8rem;line-height:1.65;margin-top:4px;color:inherit;opacity:.85}\n.stat-card strong,.invoice-register-values strong,.summary-line strong,.summary-due strong,.line-total,.table-footer-total strong{white-space:normal;overflow-wrap:anywhere;line-height:1.55;min-width:0}\n")
print("Arabic amounts, zakat basis and full invoice printing applied.")
