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
        var details = await _service.GetInvoiceReportDataAsync(invoiceId);
        return await Task.Run(() =>
        {
            var path = Path.Combine(FileSystem.CacheDirectory, $"Invoice-{invoiceId}-{Guid.NewGuid():N}.pdf");
            using var document = new AndroidPdfDocument();
            var writer = new PdfWriter(document, "فاتورة بيع", details.Farm.Name);
            WriteInvoiceDetails(writer, details);
            WritePayments(writer, details.Invoice, details.Receipts);
            writer.Finish(path);
            return path;
        });
#else
        throw new PlatformNotSupportedException();
#endif
    }

    public async Task<string> CreateAnnualInvoicesPdfAsync(long farmId, int year)
    {
#if ANDROID
        var data = await _service.GetAnnualReportDataAsync(farmId, year);
        var summary = data.Summary;
        var rows = data.Invoices;
        return await Task.Run(() =>
        {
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
            foreach (var details in rows.OrderBy(x => x.Invoice.InvoiceDate).ThenBy(x=>x.Invoice.Id))
            {
                writer.PageBreak("فاتورة بيع", details.Farm.Name);
                WriteInvoiceDetails(writer, details);
                WritePayments(writer, details.Invoice, details.Receipts);
            }
            writer.Finish(path);
            return path;
        });
#else
        throw new PlatformNotSupportedException();
#endif
    }

#if ANDROID
    private static string Numeric(decimal value,bool count=false) =>
        decimal.Round(value,2,MidpointRounding.AwayFromZero).ToString(count?"N0":"N2",System.Globalization.CultureInfo.InvariantCulture);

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

    public Task<string> JournalAsync(DateTime from, DateTime until, List<Balance> balances,List<Posting> period,string account) =>
        Task.Run(()=>Journal(from,until,balances,period,account));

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

    private static void WriteInvoiceDetails(PdfWriter writer, InvoiceReportData details)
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
            writer.TableRow(itemName, Numeric(item.Quantity,true), Numeric(item.UnitPrice), Numeric(item.TotalPrice));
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
                writer.TableRow(expenseName, Numeric(expense.Amount), expense.Notes ?? "-", "");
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
        var data = await _service.GetAnnualReportDataAsync(farmId, year);
        var summary = data.Summary;
        var rows = data.CultivationRows;
        var payments = data.DebtPayments;
        var paymentsByExpense = payments.GroupBy(x => x.CultivationExpenseId)
            .ToDictionary(x => x.Key, x => x.OrderBy(p => p.PaymentDate).ToList());
        return await Task.Run(() =>
        {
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
            writer.NumberValue("تقدير الربح المتاح للتوزيع", summary.SafeDistributableProfit);
            writer.Paragraph("التقدير حتى نهاية السنة، بعد استرداد الخسائر والالتزامات والدفعات المسجلة؛ أرصدة الصندوق والبنك مشتركة بين المزارع.");
            writer.Space(10);
            writer.Section("تفاصيل الخسائر والديون");
            writer.TableHeader("النوع / الدائن", "الإجمالي", "المدفوع", "المتبقي");
            foreach (var row in rows)
            {
                var title = row.ExpenseTypeName +
                            (string.IsNullOrWhiteSpace(row.CreditorName) ? "" : $" — {row.CreditorName}");
                writer.TableRow(title, Numeric(row.Expense.Amount),
                    Numeric(row.Expense.PaidAmount), Numeric(row.Outstanding));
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
        });
#else
        throw new PlatformNotSupportedException();
#endif
    }

    public Task<string> ArchivePdfAsync(ArchiveReport report)
    {
#if ANDROID
        return Task.Run(()=>
        {
            var path=Path.Combine(FileSystem.CacheDirectory,$"Archive-{report.Code}-{Guid.NewGuid():N}.pdf");
            using var document=new AndroidPdfDocument();
            var writer=new PdfWriter(document,report.Title,report.Period+" · توقيت اليمن");
            writer.Title("ملخص سجلات الفترة");
            writer.Paragraph(report.Totals);
            if(report.Initial>0)writer.Paragraph("الأرشفة الأولية توثّق بيانات موجودة عند بدء السجل ولا تؤثر في الأرصدة.");
            if(report.Imported>0)writer.Paragraph("السجلات المستوردة من ملفات سابقة للقراءة فقط. عددها "+report.Imported);
            foreach(var row in report.Lines)
            {
                writer.EnsureGroup();
                writer.Section(row.Group+" · "+row.Verb+(row.Imported?" · مستورد":""));
                writer.Paragraph(ArchiveReport.DayLabel(row.Time)+" · "+row.Clock+" · "+row.Subject);
                foreach(var field in row.Fields)
                {
                    if(field.Previous!=null)writer.KeyValue(field.Name+" سابقًا",field.Previous);
                    writer.KeyValue(field.Name+(field.Previous!=null?" الآن":""),field.Value);
                }
                writer.SmallText("مرجع السجل · "+row.Reference[..8].ToUpperInvariant());
                writer.Space(12);
            }
            writer.Finish(path);
            return path;
        });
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
        private readonly AndroidTypeface _normalFont=PdfArabicText.Font(false);
        private readonly AndroidTypeface _boldFont=PdfArabicText.Font(true);
        private string _header;
        private string _subHeader;
        private AndroidPdfDocument.Page? _page;
        private AndroidCanvas? _canvas;
        private readonly AndroidPaint _paint = new(AndroidPaintFlags.AntiAlias);
        private int _pageNumber;
        private float _y;
        private string[]? _tableHead;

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

            _paint.SetTypeface(_boldFont);
            _paint.TextAlign = AndroidPaint.Align.Right;
            _paint.Color = AndroidColor.Rgb(35,37,41);
            _paint.TextSize = 15;
            PdfArabicText.Draw(_canvas!, PdfLines.Fit(_header,t=>_paint.MeasureText(t),350), Right, 37, _paint);

            _paint.SetTypeface(_normalFont);
            _paint.TextSize = 10;
            _paint.Color = AndroidColor.DarkGray;
            PdfArabicText.Draw(_canvas!, PdfLines.Fit(_subHeader,t=>_paint.MeasureText(t),350), Right, 63, _paint);
            _paint.TextAlign = AndroidPaint.Align.Left;
            PdfArabicText.Draw(_canvas!, "عواد سوفت — Awad Soft", Left, 37, _paint);
            PdfArabicText.Draw(_canvas!, $"صفحة {_pageNumber}", Left, 63, _paint);
            _paint.Color=AndroidColor.Rgb(201,161,81);
            _canvas.DrawRect(Left,75,Right,78,_paint);
            _y = 90;
        }

        private void Ensure(float required) { if (_y + required > Bottom) NewPage(); }

        public void PageBreak(string header, string subHeader) { _tableHead=null; _header=header; _subHeader=subHeader; NewPage(); }

        public void EnsureGroup()=>Ensure(115);

        public void Title(string text)
        {
            _tableHead=null;
            TextBlock(text,18,true,AndroidColor.Rgb(35,37,41),AndroidPaint.Align.Center!);
            Space(8);
        }

        public void Section(string text)
        {
            _tableHead=null;
            TextBlock(text,13,true,AndroidColor.Rgb(128,91,30),AndroidPaint.Align.Right!);
            Ensure(8);
            _paint.StrokeWidth = 1;
            _canvas!.DrawLine(Left, _y+1, Right, _y+1, _paint);
            _y += 8;
        }

        public void KeyValue(string label, string value)
        {
            _paint.TextSize = 11;
            _paint.SetTypeface(_boldFont);
            _paint.Color = AndroidColor.Black;
            _paint.TextAlign = AndroidPaint.Align.Right;
            if (_paint.MeasureText(label)+_paint.MeasureText(value)>490){Paragraph(label+"  ·  "+value);return;}
            var height=Math.Max(26,_paint.FontSpacing+5);
            Ensure(height);
            _paint.TextSize=11;
            _paint.SetTypeface(_boldFont);
            _paint.Color=AndroidColor.Black;
            _paint.TextAlign=AndroidPaint.Align.Right;
            var baseline=_y-_paint.Ascent()+1;
            PdfArabicText.Draw(_canvas!, label, Right, baseline, _paint);
            _paint.SetTypeface(_normalFont);
            _paint.TextAlign = AndroidPaint.Align.Left;
            PdfArabicText.Draw(_canvas!, value, Left, baseline, _paint);
            _y += height;
        }

        public void NumberValue(string label, decimal value, bool count=false)
        {
            KeyValue(label, Numeric(value,count));
            Paragraph(count?ArabicNumbers.Words(value):ArabicNumbers.MoneyWords(value));
        }

        public void Paragraph(string text) => TextBlock(text,10,false,AndroidColor.Black,AndroidPaint.Align.Right!);

        private void TextBlock(string text,float size,bool bold,AndroidColor color,AndroidPaint.Align alignment)
        {
            _paint.SetTypeface(bold?_boldFont:_normalFont);
            _paint.TextSize = size;
            _paint.Color = color;
            _paint.TextAlign = alignment;
            using var lines=PdfArabicText.CreateLines(text,_paint,510);
            for(var line=0;line<lines.Count;line++)
            {
                var height=Math.Max(19,lines.Height(line)+3);
                Ensure(height);
                _paint.SetTypeface(bold?_boldFont:_normalFont);
                _paint.TextSize = size;
                _paint.Color = color;
                _paint.TextAlign = alignment;
                lines.DrawLine(_canvas!,line,alignment==AndroidPaint.Align.Center?Width/2f:Right,_y+1);
                _y += height;
            }
        }

        public void TableHeader(string c1, string c2, string c3, string c4)
        {
            _tableHead=[c1,c2,c3,c4];
            Ensure(70);
            DrawTableHeader();
        }

        public void TableRow(string c1, string c2, string c3, string c4)
        {
            TableFont(false);
            var values=new[]{c1,c2,c3,c4};
            var lines=new List<PdfArabicText.TextLines>(4);
            try
            {
                for(var i=0;i<values.Length;i++)lines.Add(PdfArabicText.CreateLines(values[i],_paint,ColumnWidth(i)));
                var total=lines.Max(x=>x.Count);
                var lineHeight=Math.Max(16,lines.Max(x=>x.MaximumHeight)+2);
                var required=total*lineHeight+10;
                if(_y+required>Bottom && required<Bottom-160){NewPage();DrawTableHeader();}
                var offset=0;
                while(offset<total)
                {
                    var count=Math.Min(total-offset,(int)((Bottom-_y-10)/lineHeight));
                    if(count<=0){NewPage();DrawTableHeader();continue;}
                    var height=count*lineHeight+10;
                    _paint.Color=AndroidColor.Rgb(218,213,201);
                    _paint.SetStyle(AndroidPaint.Style.Stroke);
                    _canvas!.DrawRect(Left,_y,Right,_y+height,_paint);
                    _paint.SetStyle(AndroidPaint.Style.Fill);
                    TableFont(false);
                    for(var column=0;column<4;column++)
                        for(var row=0;row<count && offset+row<lines[column].Count;row++)
                            lines[column].DrawLine(_canvas!,offset+row,Columns[column],_y+4+row*lineHeight);
                    _y+=height+2;
                    offset+=count;
                }
            }
            finally {foreach(var block in lines)block.Dispose();}
        }

        private static readonly float[] Columns=[Right-5,392,282,162];
        private static float ColumnWidth(int i)=>Columns[i]-(i==3?Left:Columns[i+1])-8;
        private void TableFont(bool bold)
        {
            _paint.SetTypeface(bold?_boldFont:_normalFont);
            _paint.TextSize = 9;
            _paint.Color = AndroidColor.Black;
            _paint.TextAlign = AndroidPaint.Align.Right;
        }

        private void DrawTableHeader()
        {
            if(_tableHead==null)return;
            TableFont(true);
            var height=Math.Max(27,_paint.FontSpacing+10);
            _paint.Color=AndroidColor.Rgb(246,235,207);
            _paint.SetStyle(AndroidPaint.Style.Fill);
            _canvas!.DrawRect(Left,_y,Right,_y+height,_paint);
            TableFont(true);
            for(var i=0;i<4;i++)
                PdfArabicText.Draw(_canvas!,PdfLines.Fit(_tableHead[i],t=>_paint.MeasureText(t),ColumnWidth(i)),Columns[i],_y+4-_paint.Ascent(),_paint);
            _y+=height+2;
        }

        public void SmallText(string text)
        {
            TextBlock(text,8,false,AndroidColor.DarkGray,AndroidPaint.Align.Right!);
        }

        public void Space(float amount) { Ensure(amount); _y += amount; }

        public void Finish(string path)
        {
            if (_page is not null) { _document.FinishPage(_page); _page = null; }
            using var stream = File.Create(path);
            _document.WriteTo(stream);
        }

    }
#endif
}
