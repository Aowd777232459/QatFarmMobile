using QatFarm.Mobile.Models;
using Microsoft.Maui.Storage;
#if ANDROID
using Color = Android.Graphics.Color;
using Paint = Android.Graphics.Paint;
using PaintFlags = Android.Graphics.PaintFlags;
using Typeface = Android.Graphics.Typeface;
using TypefaceStyle = Android.Graphics.TypefaceStyle;
using PdfDocument = Android.Graphics.Pdf.PdfDocument;
#endif

namespace QatFarm.Mobile.Services;

public static class AnalyticalPdf
{
    public static async Task<string> CreateAsync(QatFarmService service, string farmName,
        DateTime from, DateTime to, IReadOnlyList<SettlementLine> rows, FarmSettlementPolicy policy,
        decimal opening, decimal newLoss, decimal closing, bool single=false, IReadOnlyList<PartnerEntry>? partnerEntries=null, decimal partnerOpening=0, decimal partnerClosing=0)
    {
        var data=await service.GetAnalyticalReportDataAsync(policy.FarmId,from,to,single?rows.Single().Invoice.Id:null);
        return await CreateAsync(data);
    }

    public static Task<string> CreateAsync(AnalyticalReportData data)
    {
#if ANDROID
        return Task.Run(() =>
        {
            var normalFont=PdfArabicText.Font(false);
            var boldFont=PdfArabicText.Font(true);
            var farmName=data.FarmName;
            var from=data.From;var to=data.To;var policy=data.Policy;var rows=data.Rows;
            var opening=data.Opening;var newLoss=data.NewLoss;var closing=data.Closing;
            var partnerEntries=data.PartnerRows;
            var partnerOpening=data.PartnerOpening;var partnerClosing=data.PartnerClosing;
            var single=data.Single;
            using var doc=new PdfDocument();
            using var paint=new Paint(PaintFlags.AntiAlias);
            PdfDocument.Page? page=null;
            int number=0; float y=0;
            var slate=Color.Rgb(35,37,41); var gold=Color.Rgb(181,143,73);
            void NewPage()
            {
                if(page is not null)doc.FinishPage(page);
                page=doc.StartPage(new PdfDocument.PageInfo.Builder(595,842,++number).Create())!;
                var c=page.Canvas!;
                c.DrawColor(Color.White);
                paint.Color=slate;c.DrawRect(24,24,571,125,paint);
                paint.TextAlign=Paint.Align.Right;paint.Color=Color.White;paint.TextSize=11;
                paint.SetTypeface(boldFont);
                PdfArabicText.Draw(c,"عواد سوفت — Awad Soft",555,45,paint);
                paint.TextAlign=Paint.Align.Left;PdfArabicText.Draw(c,"صفحة "+number,35,45,paint);
                paint.TextAlign=Paint.Align.Right;paint.TextSize=15;
                PdfArabicText.Draw(c,single?"فاتورة البيع وكشف تصفية العائد الزراعي":"تقرير تصفية العائد الزراعي",555,80,paint);
                paint.TextSize=10;paint.SetTypeface(normalFont);
                PdfArabicText.Draw(c,PdfLines.Fit(farmName,t=>paint.MeasureText(t),510),555,108,paint);
                paint.Color=gold;c.DrawRect(24,125,571,128,paint);
                y=144;
            }
            void Line(string value,bool heading=false)
            {
                paint.TextSize=heading?15:11;
                paint.SetTypeface(heading?boldFont:normalFont);
                paint.TextAlign=Paint.Align.Right;paint.Color=heading?slate:Color.Black;
                using var lines=PdfArabicText.CreateLines(value,paint,510);
                for(var line=0;line<lines.Count;line++){
                    var height=Math.Max(heading?27:19,lines.Height(line)+3);
                    if(y+height>800){NewPage();paint.TextSize=heading?15:11;paint.SetTypeface(heading?boldFont:normalFont);}
                    paint.TextAlign=Paint.Align.Right;paint.Color=heading?slate:Color.Black;
                    lines.DrawLine(page!.Canvas!,line,555,y+1);y+=height;
                }
            }
            void Amount(string label,decimal value){Line(label+" : "+decimal.Round(value,2,MidpointRounding.AwayFromZero).ToString("N2",System.Globalization.CultureInfo.InvariantCulture));Line(ArabicNumbers.MoneyWords(value));}
            NewPage();
            Line("المزرعة: "+farmName);
            Line($"الفترة: {from:yyyy/MM/dd} — {to:yyyy/MM/dd}");
            Line("تصفية تشغيلية قبل الحسابات الشخصية والرأسمالية",true);
            Line("الملكية الخاصة "+ArabicNumbers.Percent(policy.OwnerPercent));
            Line("المناصفة من حصة الشريك "+ArabicNumbers.Percent(policy.ShareOfPartnerPercent));
            if(!single){
                Amount("إجمالي إيرادات المبيعات",rows.Sum(x=>x.Invoice.GrossAmount));
                Amount("المصروفات التشغيلية المباشرة",rows.Sum(x=>x.Invoice.TotalExpenses));
                Amount("الزكاة المحتسبة",rows.Sum(x=>x.Invoice.ZakatAmount));
                Amount("الرصيد الافتتاحي للخسائر",opening);
                Amount("خسائر التربية المضافة خلال الفترة",newLoss);
                Amount("الخسائر المستردة",rows.Sum(x=>x.Recovery));
                Amount("الرصيد الختامي للخسائر",closing);
                Amount("صافي العائد القابل للتوزيع",rows.Sum(x=>x.Distributable));
                Amount("استحقاق الملكية الخاصة",rows.Sum(x=>x.PrivateRight));
                Amount("استحقاق حق المناصفة",rows.Sum(x=>x.HalfRight));
                Amount("استحقاق الشريك قبل المقاصة",rows.Sum(x=>x.PartnerRight));
                var receipts=data.Collections;
                Line("تحصيل الفواتير حسب تاريخ القبض",true);
                Amount("إجمالي المقبوض في الفترة",receipts.Total);
                if(receipts.UnreconciledInvoices.Count>0)Line("تحتاج المقبوضات إلى مطابقة فواتير "+string.Join("، ",receipts.UnreconciledInvoices));
                foreach(var receipt in receipts.Items)
                    Line($"{receipt.Day:yyyy/MM/dd} · {receipt.InvoiceNumber} · {receipt.Reference} · {ArabicNumbers.Money(receipt.Amount)}");
            }
            foreach(var row in rows){
                if(!single)NewPage();
                var d=data.Invoices[row.Invoice.Id];
                var i=row.Invoice;
                Line("فاتورة رقم "+i.InvoiceNumber,true);
                Line("التاريخ: "+i.InvoiceDate.ToString("yyyy/MM/dd"));
                Line("العميل: "+(d.Customer?.Name??i.BuyerName??"غير محدد"));
                Line("الأصناف المباعة",true);
                foreach(var item in d.Items){
                    Line(d.QatTypes.GetValueOrDefault(item.QatTypeId,"غير معروف"));
                    Line("الكمية: "+item.Quantity+" — "+FarmSettlement.IntegerWords(item.Quantity));
                    Amount("سعر الوحدة",item.UnitPrice);Amount("إجمالي الصنف",item.TotalPrice);
                }
                Line("المصروفات التشغيلية المباشرة",true);
                foreach(var e in d.Expenses){Line(d.ExpenseTypes.GetValueOrDefault(e.ExpenseTypeId,"غير معروف")+" — "+(e.Notes??""));Amount("المبلغ",e.Amount);}
                Line("تصفية الإيرادات واسترداد الخسائر",true);
                Amount("إجمالي إيرادات المبيعات",i.GrossAmount);
                Amount("المصروفات التشغيلية",i.TotalExpenses);
                Line("الزكاة "+ArabicNumbers.Percent(i.ZakatPercent)+" · "+ArabicNumbers.BasisLabel(i.ZakatAfterExpenses));
                Amount("الزكاة المحتسبة",i.ZakatAmount);
                Line(i.ZakatStatus==ZakatPaymentStatus.Paid?"مسددة "+i.ZakatPaymentReference:i.ZakatStatus==ZakatPaymentStatus.Pending?"معلقة":"غير مطبقة");
                Amount("الخسارة المضافة من هذه البيعة",row.AddedLoss);
                Amount("صافي العائد قبل الاسترداد",i.GrossAmount-i.TotalExpenses-i.ZakatAmount);
                Amount("رصيد الخسائر قبل البيعة",row.Opening);
                Amount("الخسائر المستردة",row.Recovery);
                Amount("رصيد الخسائر بعد البيعة",row.Closing);
                Amount("صافي العائد القابل للتوزيع",row.Distributable);
                Line("توزيع الاستحقاقات قبل المقاصة",true);
                Amount("استحقاق الملكية الخاصة",row.PrivateRight);
                Amount("استحقاق حق المناصفة",row.HalfRight);
                Amount("إجمالي استحقاق المالك",row.PrivateRight+row.HalfRight);
                Amount("استحقاق الشريك",row.PartnerRight);
                Line("الذمم المدينة والتحصيل (الوضع الحالي للفاتورة)",true);
                Amount("المبلغ المحصل",i.AmountPaid);Amount("الرصيد المستحق على العميل",i.AmountDue);
                foreach(var payment in d.Receipts)
                    Line($"سند قبض {payment.ReferenceNumber} · {payment.PaymentDate:yyyy/MM/dd} · {ArabicNumbers.Money(payment.Amount)}");
                if(!string.IsNullOrWhiteSpace(i.Notes)) Line(i.Notes);
                Line("الاستحقاق المحاسبي لا يعني توفر النقدية. لا تخصم السلف والتحسينات من إيراد البيع.");
                Line("توقيع المحاسب: ..................     توقيع المراجع: ..................");
            }
            if(partnerEntries is not null)
            {
                NewPage();
                Line("كشف الحساب الجاري للشريك وتسوية الالتزامات",true);
                Line("رصيد موجب لصالح الشريك؛ رصيد سالب دين على الشريك.");
                Amount("الرصيد الافتتاحي",partnerOpening);
                foreach(var entry in partnerEntries){
                    Line(entry.Day.ToString("yyyy/MM/dd")+" — "+entry.Reference,true);
                    Line(entry.Memo);
                    if(entry.Movement is { } movement){
                        Amount("المبلغ الأصلي",movement.Amount);
                        Line("مصدر التمويل / المستفيد: "+movement.FundingSource);
                        if(movement.Kind=="capital"){
                            Amount("تمويل الشريك من أمواله",movement.PartnerFunded);
                            Amount("تمويل المالك من أمواله",movement.Amount-movement.PartnerFunded);
                            Amount("حصة المالك حسب الملكية الأصلية",FarmSettlement.Money(movement.Amount*policy.OwnerPercent/100));
                            Amount("حصة الشريك حسب الملكية الأصلية",movement.Amount-FarmSettlement.Money(movement.Amount*policy.OwnerPercent/100));
                            Line("تحسين رأسمالي؛ لا يخصم من رأس البيع.");
                        }else if(movement.Kind!="repayment")Line("حركة في حساب الشريك فقط وليست من مصروفات المزرعة.");
                    }
                    Amount("أثر الحركة على حساب الشريك",entry.Effect);
                    Amount("الرصيد بعد الحركة",entry.Balance);
                }
                Amount(partnerClosing<0?"الرصيد المدين المرحل على الشريك":"الرصيد المتبقي لصالح الشريك",Math.Abs(partnerClosing));
                Line("المقاصة حسابية حسب الاتفاق؛ لا تثبت دفعًا نقديًا. السندات مرتبطة بمراجعها ولا تحمل على مصروفات البيع.");
                Line("توقيع المالك: ..................     توقيع الشريك: ..................");
            }
            doc.FinishPage(page!);
            var path=Path.Combine(FileSystem.CacheDirectory,$"Analytical-{policy.FarmId}-{from:yyyyMMdd}-{to:yyyyMMdd}-{Guid.NewGuid():N}.pdf");
            using(var output=File.Create(path))doc.WriteTo(output);
            return path;
        });
#else
        throw new PlatformNotSupportedException();
#endif
    }
}
