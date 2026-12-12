#if ANDROID
using AndroidCanvas = Android.Graphics.Canvas;
using AndroidColor = Android.Graphics.Color;
using AndroidPaint = Android.Graphics.Paint;
using AndroidPaintFlags = Android.Graphics.PaintFlags;
using AndroidPdfDocument = Android.Graphics.Pdf.PdfDocument;
using AndroidTypeface = Android.Graphics.Typeface;
using AndroidTypefaceStyle = Android.Graphics.TypefaceStyle;
#endif
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Microsoft.Maui.Storage;
using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

public sealed class MobilePdfService
{
    private readonly QatFarmService _service;
    public MobilePdfService(QatFarmService service) => _service = service;

    public async Task<string> CreateInvoicePdfAsync(long invoiceId)
    {
#if ANDROID
        var details = await _service.GetInvoiceDetailsAsync(invoiceId);
        var path = Path.Combine(FileSystem.CacheDirectory, $"Invoice-{invoiceId}-{Guid.NewGuid():N}.pdf");
        using var document = new AndroidPdfDocument();
        var writer = new PdfWriter(document, "فاتورة بيع", details.Farm.Name);
        WriteInvoiceDetails(writer, details);
        WritePayments(writer, details.Invoice, await _service.InvoiceReceiptsAsync(details.Invoice.Id));
        writer.Finish(path);
        return path;
#else
        throw new PlatformNotSupportedException();
#endif
    }

    public async Task<string> CreateAnnualInvoicesPdfAsync(long farmId, int year)
    {
#if ANDROID
        var summary = await _service.GetAnnualFinanceSummaryAsync(farmId, year);
        var rows = await _service.GetInvoicesAsync(farmId, year);
        var path = Path.Combine(FileSystem.CacheDirectory, $"Invoices-{farmId}-{year}-{Guid.NewGuid():N}.pdf");
        using var document = new AndroidPdfDocument();
        var writer = new PdfWriter(document, $"تقرير الفواتير {year}", summary.FarmName);
        writer.Title($"تقرير الفواتير السنوي — {summary.FarmName} — {year}");
        writer.Section("الملخص السنوي");
        writer.NumberValue("عدد الفواتير", rows.Count(x => x.Invoice.Status == InvoiceStatus.Posted), true);
        writer.NumberValue("إجمالي المبيعات", summary.GrossSales);
        writer.NumberValue("المحصّل حتى الآن من فواتير السنة", summary.CollectedSales);
        writer.NumberValue("المقبوض خلال السنة حسب تاريخ التحصيل",summary.CollectedDuringYear);
        if(summary.CollectionIssues.Count>0)writer.Paragraph("تحتاج المقبوضات إلى مطابقة فواتير "+string.Join("، ",summary.CollectionIssues));
        writer.NumberValue("مصروفات الفواتير", summary.InvoiceExpenses);
        writer.NumberValue("الزكاة", summary.Zakat);
        writer.NumberValue("الربح المحاسبي", summary.AccountingProfit);
        foreach (var row in rows.OrderBy(x => x.Invoice.InvoiceDate))
        {
            var details = await _service.GetInvoiceDetailsAsync(row.Invoice.Id);
            writer.PageBreak("فاتورة بيع", details.Farm.Name);
            WriteInvoiceDetails(writer, details);
        WritePayments(writer, details.Invoice, await _service.InvoiceReceiptsAsync(details.Invoice.Id));
        }
        writer.Finish(path);
        return path;
#else
        throw new PlatformNotSupportedException();
#endif
    }

#if ANDROID
    private static void WritePayments(PdfWriter writer, SalesInvoice invoice, List<CustomerPayment> payments)
    {
        writer.Section("تفاصيل التحصيل");
        var first=invoice.AmountPaid-payments.Sum(x=>x.Amount);
        writer.NumberValue("دفعة البيع · "+PaymentMethodText(invoice.PaymentMethod),first);
        if(invoice.InitialCash is decimal cash){
            writer.NumberValue("نقداً",cash);
            writer.NumberValue("تحويل",first-cash);
        }
        foreach(var p in payments)
            writer.Paragraph($"{p.PaymentDate:yyyy/MM/dd} · {PaymentMethodText(p.PaymentMethod)} · {p.ReferenceNumber} · {ArabicNumbers.Money(p.Amount)}");
        writer.Space(12);
        writer.Paragraph("توقيع البائع ........................................       توقيع المستلم ........................................");
    }

    public string Journal(DateTime from, DateTime until, List<Balance> balances,List<Posting> period,string account)
    {
        using var doc=new AndroidPdfDocument();
        var writer=new PdfWriter(doc,"ميزان المراجعة ودفتر الأستاذ",$"{from:yyyy/MM/dd} — {until:yyyy/MM/dd} · ريال يمني");
        writer.Section("ميزان المراجعة · الموجب مدين والسالب دائن");
        foreach(var b in balances.Where(x=>x.Open!=0||x.Dr!=0||x.Cr!=0))
        {
            writer.Section(b.Code+" · "+Ledger.Accounts[b.Code]);
            writer.Paragraph("افتتاحي "+ArabicNumbers.Money(b.Open/100m));
            writer.Paragraph("حركة مدين "+ArabicNumbers.Money(b.Dr/100m));
            writer.Paragraph("حركة دائن "+ArabicNumbers.Money(b.Cr/100m));
            writer.Paragraph("ختامي "+ArabicNumbers.Money((b.EndDr-b.EndCr)/100m));
        }
        writer.NumberValue("إجمالي الحركة المدينة",balances.Sum(b=>b.Dr)/100m);
        writer.NumberValue("إجمالي الحركة الدائنة",balances.Sum(b=>b.Cr)/100m);
        writer.NumberValue("إجمالي الأرصدة المدينة",balances.Sum(b=>b.EndDr)/100m);
        writer.NumberValue("إجمالي الأرصدة الدائنة",balances.Sum(b=>b.EndCr)/100m);
        var result=balances.Where(b=>b.Code.StartsWith("4")||b.Code.StartsWith("5")).Sum(b=>b.Cr-b.Dr);
        writer.NumberValue("نتيجة الفترة",result/100m);
        writer.Section(account==""?"اليومية العامة":"كشف حساب "+Ledger.Accounts[account]);
        var running=account==""?0:balances.First(b=>b.Code==account).Open;
        if(account!="")writer.NumberValue("الرصيد الافتتاحي",running/100m);
        foreach(var p in period.Where(p=>account==""||account==p.Debit||account==p.Credit)){
            writer.Paragraph($"{new DateTime(p.Day):yyyy/MM/dd}  ·  {p.Memo}");
            writer.NumberValue($"مدين {Ledger.Accounts[p.Debit]} / دائن {Ledger.Accounts[p.Credit]}",p.Cents/100m);
            if(account!=""){
                running+=p.Debit==account?p.Cents:-p.Cents;
                writer.Paragraph("الرصيد "+ArabicNumbers.Money(running/100m));
            }
        }
        var file=Path.Combine(FileSystem.CacheDirectory,$"Journal-{Guid.NewGuid():N}.pdf");
        writer.Finish(file);
        return file;
    }

    private static void WriteInvoiceDetails(PdfWriter writer,
        (SalesInvoice Invoice, Farm Farm, Customer? Customer, List<SalesInvoiceItem> Items,
         List<InvoiceExpense> Expenses, Dictionary<long,string> QatTypes, Dictionary<long,string> ExpenseTypes) details)
    {
        writer.Title($"فاتورة بيع رقم {details.Invoice.InvoiceNumber}");
        writer.KeyValue("المزرعة", details.Farm.Name);
        writer.KeyValue("العميل", details.Customer?.Name ?? details.Invoice.BuyerName ?? "نقدي");
        writer.KeyValue("هاتف العميل", details.Customer?.Phone ?? details.Invoice.BuyerPhone ?? "-");
        writer.KeyValue("التاريخ", details.Invoice.InvoiceDate.ToString("yyyy/MM/dd"));
        writer.KeyValue("تاريخ الاستحقاق", details.Invoice.PaymentDueDate?.ToString("yyyy/MM/dd") ?? "-");
        writer.KeyValue("اسم المشتري", details.Invoice.BuyerName ?? "-");
        writer.KeyValue("هاتف المشتري", details.Invoice.BuyerPhone ?? "-");
        writer.KeyValue("حالة الدفع", details.Invoice.PaymentStatus == PaymentStatus.Paid ? "مدفوعة" : details.Invoice.PaymentStatus == PaymentStatus.Partial ? "جزئية" : "غير مدفوعة");
        writer.KeyValue("طريقة الدفع", PaymentMethodText(details.Invoice.PaymentMethod));
        writer.KeyValue("حالة الفاتورة", details.Invoice.Status == InvoiceStatus.Cancelled ? "ملغاة" : details.Invoice.Status == InvoiceStatus.Posted ? "مرحلة" : "مسودة");
        writer.Space(8);
        writer.Section("الأصناف");
        writer.TableHeader("الصنف", "الكمية", "السعر", "الإجمالي");
        foreach (var item in details.Items)
        {
            var itemName=details.QatTypes.GetValueOrDefault(item.QatTypeId, "غير معروف");
            writer.TableRow(itemName, item.Quantity.ToString("N0"), item.UnitPrice.ToString("N2"), item.TotalPrice.ToString("N2"));
            writer.Paragraph("الصنف: "+itemName);
            writer.Paragraph("الكمية: "+ArabicNumbers.Count(item.Quantity));
            writer.Paragraph("سعر الوحدة: "+ArabicNumbers.Money(item.UnitPrice));
            writer.Paragraph("الإجمالي: "+ArabicNumbers.Money(item.TotalPrice));
        }

        writer.Space(8);
        writer.Section("المصروفات");
        if (details.Expenses.Count == 0) writer.Paragraph("لا توجد مصروفات مرتبطة بالفاتورة.");
        else
        {
            writer.TableHeader("النوع", "المبلغ", "الملاحظة", "");
            foreach (var expense in details.Expenses)
            {
                var expenseName=details.ExpenseTypes.GetValueOrDefault(expense.ExpenseTypeId, "غير معروف");
                writer.TableRow(expenseName, expense.Amount.ToString("N2"), expense.Notes ?? "-", "");
                writer.Paragraph("المصروف: "+expenseName+" — "+ArabicNumbers.Money(expense.Amount));
                if(!string.IsNullOrWhiteSpace(expense.Notes)) writer.Paragraph("البيان: "+expense.Notes);
            }
        }

        writer.Space(8);
        writer.Section("الملخص المالي");
        writer.NumberValue("إجمالي المبيعات", details.Invoice.GrossAmount);
        writer.Paragraph("طريقة احتساب الزكاة: " + ArabicNumbers.BasisLabel(details.Invoice.ZakatAfterExpenses));
        writer.Paragraph("نسبة الزكاة: " + ArabicNumbers.Percent(details.Invoice.ZakatPercent));
        writer.NumberValue("وعاء الزكاة", ArabicNumbers.ZakatBase(details.Invoice.GrossAmount, details.Invoice.TotalExpenses, details.Invoice.ZakatAfterExpenses));
        writer.NumberValue("الزكاة", details.Invoice.ZakatAmount);
        writer.KeyValue("حالة الزكاة", ZakatStatusText(details.Invoice.ZakatStatus));
        if(details.Invoice.ZakatPaidAt.HasValue) writer.KeyValue("تاريخ سداد الزكاة", details.Invoice.ZakatPaidAt.Value.ToString("yyyy/MM/dd"));
        if(!string.IsNullOrWhiteSpace(details.Invoice.ZakatPaymentReference)) writer.Paragraph("مرجع سداد الزكاة: "+details.Invoice.ZakatPaymentReference);
        writer.NumberValue("المصروفات", details.Invoice.TotalExpenses);
        writer.NumberValue("الصافي", details.Invoice.NetAmount);
        writer.NumberValue("المدفوع", details.Invoice.AmountPaid);
        writer.NumberValue("المتبقي", details.Invoice.AmountDue);
        if (!string.IsNullOrWhiteSpace(details.Invoice.Notes))
        {
            writer.Section("ملاحظات");
            writer.Paragraph(details.Invoice.Notes);
        }
    }
#endif

    public async Task<string> CreateAnnualCultivationPdfAsync(long farmId, int year)
    {
#if ANDROID
        var summary = await _service.GetAnnualFinanceSummaryAsync(farmId, year);
        var rows = await _service.GetCultivationExpensesAsync(farmId, year);
        var payments = await _service.GetCultivationDebtPaymentsAsync(rows.Select(x => x.Expense.Id));
        var paymentsByExpense = payments.GroupBy(x => x.CultivationExpenseId)
            .ToDictionary(x => x.Key, x => x.OrderBy(p => p.PaymentDate).ToList());
        var path = Path.Combine(FileSystem.CacheDirectory, $"Cultivation-{farmId}-{year}-{Guid.NewGuid():N}.pdf");
        using var document = new AndroidPdfDocument();
        var writer = new PdfWriter(document, $"تقرير خسائر التربية {year}", summary.FarmName);
        writer.Title($"تقرير خسائر التربية — {summary.FarmName} — {year}");
        writer.Section("الملخص");
        writer.NumberValue("إجمالي المبيعات", summary.GrossSales);
        writer.NumberValue("المحصّل حتى الآن من فواتير السنة", summary.CollectedSales);
        writer.NumberValue("المقبوض خلال السنة حسب تاريخ التحصيل",summary.CollectedDuringYear);
        if(summary.CollectionIssues.Count>0)writer.Paragraph("تحتاج المقبوضات إلى مطابقة فواتير "+string.Join("، ",summary.CollectionIssues));
        writer.NumberValue("خسائر التربية", summary.CultivationExpenses);
        writer.NumberValue("ديون التربية المتبقية", summary.CultivationDebtOutstanding);
        writer.NumberValue("الربح المحاسبي", summary.AccountingProfit);
        writer.NumberValue("الربح الآمن للتوزيع", summary.SafeDistributableProfit);
        writer.Space(10);
        writer.Section("تفاصيل الخسائر والديون");
        writer.TableHeader("النوع / الدائن", "الإجمالي", "المدفوع", "المتبقي");
        foreach (var row in rows)
        {
            var title = row.ExpenseTypeName +
                        (string.IsNullOrWhiteSpace(row.CreditorName) ? "" : $" — {row.CreditorName}");
            writer.TableRow(title, row.Expense.Amount.ToString("N2"),
                row.Expense.PaidAmount.ToString("N2"), row.Outstanding.ToString("N2"));
            writer.Paragraph("الإجمالي: "+ArabicNumbers.Money(row.Expense.Amount));
            writer.Paragraph("المدفوع: "+ArabicNumbers.Money(row.Expense.PaidAmount));
            writer.Paragraph("المتبقي: "+ArabicNumbers.Money(row.Outstanding));
            writer.Paragraph($"{row.Expense.ExpenseDate:yyyy/MM/dd} | الاستحقاق: {(row.Expense.DueDate.HasValue ? row.Expense.DueDate.Value.ToString("yyyy/MM/dd") : "-")} | السند: {row.Expense.ReceiptNumber}");
            if (!string.IsNullOrWhiteSpace(row.Expense.Notes)) writer.Paragraph($"ملاحظة: {row.Expense.Notes}");
            if (paymentsByExpense.TryGetValue(row.Expense.Id, out var expensePayments))
                foreach (var payment in expensePayments)
                    writer.Paragraph($"دفعة {payment.PaymentDate:yyyy/MM/dd}: {ArabicNumbers.Money(payment.Amount)} — {PaymentMethodText(payment.PaymentMethod)} — {payment.ReferenceNumber ?? "بدون مرجع"}");
        }
        writer.Finish(path);
        return path;
#else
        throw new PlatformNotSupportedException();
#endif
    }

    public Task SharePdfAsync(string path, string title) =>
        Share.Default.RequestAsync(new ShareFileRequest { Title = title, File = new ShareFile(path) });

    private static string ZakatStatusText(ZakatPaymentStatus status) => status switch
    {
        ZakatPaymentStatus.Pending => "معلقة",
        ZakatPaymentStatus.Paid => "مدفوعة",
        ZakatPaymentStatus.NotApplicable => "غير مطبقة",
        _ => status.ToString()
    };

    private static string PaymentMethodText(PaymentMethod method) => method switch
    {
        PaymentMethod.Cash => "نقدي",
        PaymentMethod.Transfer => "تحويل",
        PaymentMethod.Credit => "آجل",
        PaymentMethod.Mixed => "مختلط",
        _ => method.ToString()
    };

#if ANDROID
    private sealed class PdfWriter
    {
        private readonly AndroidPdfDocument _document;
        private string _header;
        private string _subHeader;
        private AndroidPdfDocument.Page? _page;
        private AndroidCanvas? _canvas;
        private readonly AndroidPaint _paint = new(AndroidPaintFlags.AntiAlias);
        private int _pageNumber;
        private float _y;

        private const int Width = 595;
        private const int Height = 842;
        private const float Right = 555;
        private const float Left = 40;
        private const float Bottom = 800;

        public PdfWriter(AndroidPdfDocument document, string header, string subHeader)
        {
            _document = document;
            _header = header;
            _subHeader = subHeader;
            NewPage();
        }

        private void NewPage()
        {
            if (_page is not null) _document.FinishPage(_page);
            _pageNumber++;
            var info = new AndroidPdfDocument.PageInfo.Builder(Width, Height, _pageNumber).Create();
            _page = _document.StartPage(info)!;
            _canvas = _page.Canvas!;
            _canvas.DrawColor(AndroidColor.White);

            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Bold));
            _paint.TextAlign = AndroidPaint.Align.Right;
            _paint.Color = AndroidColor.Rgb(35,37,41);
            _paint.TextSize = 16;
            _canvas.DrawText(_header, Right, 35, _paint);

            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Normal));
            _paint.TextSize = 10;
            _paint.Color = AndroidColor.DarkGray;
            _canvas.DrawText(PdfLines.Fit(_subHeader,t=>_paint.MeasureText(t),350), Right, 53, _paint);
            _paint.TextAlign = AndroidPaint.Align.Left;
            _canvas.DrawText($"صفحة {_pageNumber}", Left, 35, _paint);
            _canvas.DrawText("عواد سوفت — Awad Soft", Left, 53, _paint);
            _paint.Color=AndroidColor.Rgb(201,161,81);
            _canvas.DrawRect(Left,62,Right,65,_paint);
            _y = 75;
        }

        private void Ensure(float required) { if (_y + required > Bottom) NewPage(); }

        public void PageBreak(string header, string subHeader) { _header=header; _subHeader=subHeader; NewPage(); }

        public void Title(string text)
        {
            Ensure(50);
            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Bold));
            _paint.TextSize = 20;
            _paint.Color = AndroidColor.Rgb(35,37,41);
            _paint.TextAlign = AndroidPaint.Align.Center;
            if (_paint.MeasureText(text)>505){Paragraph(text);return;}
            _canvas!.DrawText(text, Width / 2f, _y + 25, _paint);
            _y += 48;
        }

        public void Section(string text)
        {
            Ensure(36);
            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Bold));
            _paint.TextSize = 14;
            _paint.Color = AndroidColor.Rgb(128,91,30);
            _paint.TextAlign = AndroidPaint.Align.Right;
            if (_paint.MeasureText(text)>505){Paragraph(text);return;}
            _canvas!.DrawText(text, Right, _y + 20, _paint);
            _paint.StrokeWidth = 1;
            _canvas.DrawLine(Left, _y + 27, Right, _y + 27, _paint);
            _y += 34;
        }

        public void KeyValue(string label, string value)
        {
            Ensure(26);
            _paint.TextSize = 11;
            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Bold));
            _paint.Color = AndroidColor.Black;
            _paint.TextAlign = AndroidPaint.Align.Right;
            if (_paint.MeasureText(label)+_paint.MeasureText(value)>490){Paragraph(label+"  ·  "+value);return;}
            _canvas!.DrawText(label, Right, _y + 17, _paint);
            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Normal));
            _paint.TextAlign = AndroidPaint.Align.Left;
            _canvas.DrawText(value, Left, _y + 17, _paint);
            _y += 24;
        }

        public void NumberValue(string label, decimal value, bool count=false)
        {
            KeyValue(label, value.ToString(count?"N0":"N2"));
            Paragraph(count?ArabicNumbers.Words(value):ArabicNumbers.MoneyWords(value));
        }

        public void Paragraph(string text)
        {
            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Normal));
            _paint.TextSize = 10;
            foreach (var line in PdfLines.Wrap(text, t=>_paint.MeasureText(t),510))
            {
                Ensure(20);
                _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Normal));
                _paint.TextSize = 10;
                _paint.Color = AndroidColor.Black;
                _paint.TextAlign = AndroidPaint.Align.Right;
                _canvas!.DrawText(line, Right, _y + 15, _paint);
                _y += 19;
            }
        }

        public void TableHeader(string c1, string c2, string c3, string c4)
        {
            Ensure(30);
            _paint.Color = AndroidColor.Rgb(246,235,207);
            _paint.SetStyle(AndroidPaint.Style.Fill);
            _canvas!.DrawRect(Left, _y, Right, _y + 26, _paint);
            DrawTableText(c1, c2, c3, c4, true);
            _y += 28;
        }

        public void TableRow(string c1, string c2, string c3, string c4)
        {
            Ensure(34);
            _paint.Color = AndroidColor.Rgb(210, 220, 214);
            _paint.SetStyle(AndroidPaint.Style.Stroke);
            _canvas!.DrawRect(Left, _y, Right, _y + 30, _paint);
            _paint.SetStyle(AndroidPaint.Style.Fill);
            DrawTableText(Trim(c1, 28), Trim(c2, 16), Trim(c3, 20), Trim(c4, 16), false);
            _y += 31;
        }

        private void DrawTableText(string c1, string c2, string c3, string c4, bool bold)
        {
            var xs = new[] { Right - 5, 392f, 282f, 162f };
            var values = new[] { c1, c2, c3, c4 };
            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", bold ? AndroidTypefaceStyle.Bold : AndroidTypefaceStyle.Normal));
            _paint.TextSize = 9;
            _paint.Color = AndroidColor.Black;
            _paint.TextAlign = AndroidPaint.Align.Right;
            for (var i = 0; i < values.Length; i++)
            {
                var width=xs[i]-(i==3?Left:xs[i+1])-6;
                _canvas!.DrawText(PdfLines.Fit(values[i], t=>_paint.MeasureText(t), width), xs[i], _y + 18, _paint);
            }
        }

        public void SmallText(string text)
        {
            Ensure(18);
            _paint.SetTypeface(AndroidTypeface.Create("sans-serif", AndroidTypefaceStyle.Normal));
            _paint.TextSize = 8;
            _paint.Color = AndroidColor.DarkGray;
            _paint.TextAlign = AndroidPaint.Align.Right;
            _canvas!.DrawText(Trim(text, 90), Right, _y + 12, _paint);
            _y += 16;
        }

        public void Space(float amount) { Ensure(amount); _y += amount; }

        public void Finish(string path)
        {
            if (_page is not null) { _document.FinishPage(_page); _page = null; }
            using var stream = File.Create(path);
            _document.WriteTo(stream);
        }

        private static string Trim(string? value, int max)
        {
            value ??= string.Empty;
            return value.Length <= max ? value : value[..(max - 1)] + "…";
        }
    }
#endif
}
