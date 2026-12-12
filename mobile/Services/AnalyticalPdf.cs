using QatFarm.Mobile.Models;
using Microsoft.Maui.Storage;
using System.Globalization;
#if ANDROID
using Color = Android.Graphics.Color;
using Paint = Android.Graphics.Paint;
using PaintFlags = Android.Graphics.PaintFlags;
using Typeface = Android.Graphics.Typeface;
using TypefaceStyle = Android.Graphics.TypefaceStyle;
using PdfDocument = Android.Graphics.Pdf.PdfDocument;
using StaticLayout = Android.Text.StaticLayout;
using TextPaint = Android.Text.TextPaint;
using TextDirectionHeuristics = Android.Text.TextDirectionHeuristics;
using Layout = Android.Text.Layout;
#endif

namespace QatFarm.Mobile.Services;

public static class AnalyticalPdf
{
    public static async Task<string> CreateAsync(QatFarmService service, string farmName,
        DateTime from, DateTime to, IReadOnlyList<SettlementLine> rows, FarmSettlementPolicy policy,
        decimal opening, decimal newLoss, decimal closing, bool single=false, IReadOnlyList<PartnerEntry>? partnerEntries=null, decimal partnerOpening=0, decimal partnerClosing=0, AnalyticalCollectionReport? collections=null)
    {
#if ANDROID
        using var doc=new PdfDocument();
        using var paint=new Paint(PaintFlags.AntiAlias);
        PdfDocument.Page? page=null;
        int number=0; float y=0;
        var slate=Color.Rgb(32,34,37); var gold=Color.Rgb(190,151,78);
        using var regular=Typeface.Create("sans-serif",TypefaceStyle.Normal);
        using var bold=Typeface.Create("sans-serif",TypefaceStyle.Bold);
        using var type=new TextPaint(PaintFlags.AntiAlias);
        using var headerPaint=new TextPaint(PaintFlags.AntiAlias);
        const int width=513;
        const int bottom=798;
        // Android StaticLayout runs the Unicode BiDi algorithm and Arabic shaping; a canvas
        // right alignment alone does not correctly handle embedded IDs, dates and amounts.
        void Draw(string value,float top,float maxWidth,int size,Color color,bool heavy=false)
        {
            headerPaint.TextSize=size;headerPaint.Color=color;headerPaint.SetTypeface(heavy?bold:regular);
            using var builder=StaticLayout.Builder.Obtain(value,0,value.Length,headerPaint,(int)maxWidth);
            using var layout=builder.SetTextDirection(TextDirectionHeuristics.Rtl!).SetAlignment(Layout.Alignment.AlignNormal)
                .SetIncludePad(false).SetMaxLines(1).SetEllipsize(Android.Text.TextUtils.TruncateAt.End).Build();
            var c=page!.Canvas;
            c.Save();c.Translate(555-maxWidth,top);layout.Draw(c);c.Restore();
        }
        void NewPage()
        {
            if(page is not null)doc.FinishPage(page);
            page=doc.StartPage(new PdfDocument.PageInfo.Builder(595,842,++number).Create());
            var c=page.Canvas;
            c.DrawColor(Color.White);
            paint.Color=slate;c.DrawRect(24,24,571,83,paint);
            Draw(single?"فاتورة البيع وكشف تصفية العائد الزراعي":"تقرير تصفية العائد الزراعي",33,405,17,Color.White,true);
            Draw(Safe(farmName),57,405,11,Color.White);
            paint.Color=gold;c.DrawRect(24,84,571,87,paint);
            const string brand="عواد سوفت";
            headerPaint.TextSize=10;headerPaint.Color=gold;headerPaint.SetTypeface(bold);
            using(var brandBuilder=StaticLayout.Builder.Obtain(brand,0,brand.Length,headerPaint,92))
            {
                using var mark=brandBuilder.SetTextDirection(TextDirectionHeuristics.Rtl!).SetIncludePad(false).Build();
                c.Save();c.Translate(34,42);mark.Draw(c);c.Restore();
            }
            paint.TextAlign=Paint.Align.Left;paint.Color=Color.White;paint.TextSize=9;
            paint.SetTypeface(regular);
            c.DrawText("AWAD SOFT",35,66,paint);
            paint.Color=gold;c.DrawRect(24,811,571,812,paint);
            Draw("صفحة "+number.ToString(CultureInfo.InvariantCulture),817,width,10,slate);
            y=102;
        }
        void Line(string value,bool heading=false)
        {
            value = value.Replace("\r","").Trim();
            if(value.Length==0)return;
            if(heading && y>bottom-54)NewPage();
            type.TextSize=heading?15:11;type.Color=heading?slate:Color.Black;
            type.SetTypeface(heading?bold:regular);
            using var builder=StaticLayout.Builder.Obtain(value,0,value.Length,type,width);
            using var layout=builder.SetTextDirection(TextDirectionHeuristics.Rtl!).SetAlignment(Layout.Alignment.AlignNormal)
                .SetIncludePad(false).SetLineSpacing(4,1).Build();
            for(var i=0;i<layout.LineCount;){
                var top=layout.GetLineTop(i);
                var end=i;
                while(end<layout.LineCount && y+layout.GetLineTop(end+1)-top<=bottom)end++;
                if(end==i){NewPage();continue;}
                var height=layout.GetLineTop(end)-top;
                var c=page!.Canvas;
                c.Save();c.ClipRect(42,y,555,y+height);
                c.Translate(42,y-top);layout.Draw(c);c.Restore();
                y+=height; i=end;
                if(i<layout.LineCount)NewPage();
            }
            y+=heading?7:3;
        }
        static string Ltr(string v)=>"\u2066"+v+"\u2069";
        static string Num(decimal v)=>Ltr(v.ToString("N2",CultureInfo.InvariantCulture));
        static string Date(DateTime day)=>Ltr(day.ToString("yyyy/MM/dd",CultureInfo.InvariantCulture));
        static string Safe(string? value)=>string.IsNullOrWhiteSpace(value)?"غير محدد":
            new string(value.Where(ch=>ch is not ('\u061c' or '\u200e' or '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')).ToArray());
        void Amount(string label,decimal value){if(y>bottom-50)NewPage();Line(label+" : "+Num(value));Line(FarmSettlement.Words(value));}
        void Count(string label,long value){if(y>bottom-50)NewPage();Line(label+" : "+Ltr(value.ToString("N0",CultureInfo.InvariantCulture)));Line(FarmSettlement.IntegerWords(value));}
        void CollectionLines(string title)
        {
            if(collections is null)return;
            Line(title,true);
            Amount("إجمالي المقبوض المثبت",collections.Total);
            if(collections.UnreconciledInvoices.Count>0)
                Line("تنبيه: مبالغ أولية غير قابلة للمطابقة لم تُحتسب للفواتير: "+string.Join("، ",collections.UnreconciledInvoices.Select(x=>Ltr(Safe(x)))));
            if(collections.Items.Count==0)Line("لا توجد مقبوضات مرتبطة مثبتة.");
            foreach(var receipt in collections.Items){
                Line(Date(receipt.Day)+" — فاتورة "+Ltr(Safe(receipt.InvoiceNumber))+" — "+Safe(receipt.Reference));
                Amount("مبلغ القبض",receipt.Amount);
            }
        }
        NewPage();
        Line("الفترة: "+Date(from)+" — "+Date(to));
        Line("تاريخ إعداد المستند: "+Date(DateTime.Now));
        Line("تصفية تشغيلية قبل الحسابات الشخصية والرأسمالية",true);
        Line("النسب: ملكية خاصة "+Ltr(policy.OwnerPercent.ToString("0.##",CultureInfo.InvariantCulture)+"%")+" ("+FarmSettlement.IntegerWords((long)policy.OwnerPercent)+
             ")؛ نسبة المناصفة من حصة الشريك "+Ltr(policy.ShareOfPartnerPercent.ToString("0.##",CultureInfo.InvariantCulture)+"%")+" ("+FarmSettlement.IntegerWords((long)policy.ShareOfPartnerPercent)+")");
        if(!single){
            Count("عدد فواتير الفترة",rows.Count);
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
            CollectionLines("مقبوضات الفواتير حسب تاريخ القبض");
            Line("تشمل المقبوضات فواتير سابقة عند القبض في هذه الفترة. لا تشمل السندات غير المرتبطة بفاتورة ولا تشمل المبالغ الأولية غير القابلة للمطابقة.");

        }
        foreach(var row in rows){
            if(!single)NewPage();
            var d=await service.GetInvoiceDetailsAsync(row.Invoice.Id);
            var i=row.Invoice;
            if(d.Invoice.Status!=InvoiceStatus.Posted || d.Invoice.FarmId!=policy.FarmId ||
                d.Invoice.InvoiceDate!=i.InvoiceDate || d.Invoice.GrossAmount!=i.GrossAmount ||
                d.Invoice.TotalExpenses!=i.TotalExpenses || d.Invoice.ZakatAmount!=i.ZakatAmount)
                throw new InvalidOperationException("تغيّرت إحدى الفواتير أثناء إعداد التقرير. حدّث التقرير وحاول مجددًا.");
            Line("فاتورة رقم "+Ltr(Safe(i.InvoiceNumber)),true);
            Line("التاريخ: "+Date(i.InvoiceDate));
            if(i.PaymentDueDate is { } dueDate)Line("تاريخ الاستحقاق: "+Date(dueDate));
            Line("العميل: "+Safe(d.Customer?.Name??i.BuyerName));
            if(!string.IsNullOrWhiteSpace(d.Customer?.Phone??i.BuyerPhone))
                Line("هاتف العميل: "+Ltr(Safe(d.Customer?.Phone??i.BuyerPhone)));
            Line("طريقة الدفع عند البيع: "+(i.PaymentMethod switch {
                PaymentMethod.Cash=>"نقدي",PaymentMethod.Transfer=>"تحويل",PaymentMethod.Credit=>"آجل",
                PaymentMethod.Mixed=>"مختلط",_=>"غير محدد"}));
            Line("الأصناف المباعة",true);
            if(d.Items.Count==0)Line("لا توجد أصناف.");
            var index=0;
            foreach(var item in d.Items.OrderBy(x=>x.Id)){
                Line("بند "+Ltr((++index).ToString(CultureInfo.InvariantCulture))+" — "+Safe(d.QatTypes.GetValueOrDefault(item.QatTypeId,"غير معروف")),true);
                Count("الكمية",item.Quantity);
                Amount("سعر الوحدة",item.UnitPrice);Amount("إجمالي الصنف",item.TotalPrice);
            }
            Count("مجموع الحبات",d.Items.Sum(x=>(long)x.Quantity));
            Line("المصروفات التشغيلية المباشرة",true);
            if(d.Expenses.Count==0)Line("لا توجد مصروفات تشغيلية مباشرة.");
            foreach(var e in d.Expenses.OrderBy(x=>x.Id)){Line(Safe(d.ExpenseTypes.GetValueOrDefault(e.ExpenseTypeId,"غير معروف"))+
                (string.IsNullOrWhiteSpace(e.Notes)?"":" — "+Safe(e.Notes)));Amount("المبلغ",e.Amount);}
            Line("تصفية الإيرادات واسترداد الخسائر",true);
            Amount("إجمالي إيرادات المبيعات",i.GrossAmount);
            Amount("المصروفات التشغيلية",i.TotalExpenses);
            Line("أساس احتساب الزكاة: "+(i.ZakatAfterExpenses?"بعد خصم المصروفات التشغيلية":"قبل خصم المصروفات التشغيلية"));
            Line("نسبة الزكاة: "+Ltr(i.ZakatPercent.ToString("0.##",CultureInfo.InvariantCulture)+"%"));
            Amount("الزكاة المحتسبة",i.ZakatAmount);
            Line("حالة الزكاة الحالية: "+(d.Invoice.ZakatStatus switch {
                ZakatPaymentStatus.Paid=>"مسددة", ZakatPaymentStatus.NotApplicable=>"غير مستحقة", _=>"مستحقة غير مسددة"}));
            if(d.Invoice.ZakatPaidAt is { } paidAt)Line("تاريخ تسديد الزكاة: "+Date(paidAt));
            Amount("صافي العائد قبل الاسترداد",i.GrossAmount-i.TotalExpenses-i.ZakatAmount);
            Amount("رصيد الخسائر قبل البيعة",row.Opening);
            Amount("خسارة البيعة المضافة",row.AddedLoss);
            Amount("الخسائر المستردة",row.Recovery);
            Amount("رصيد الخسائر بعد البيعة",row.Closing);
            Amount("صافي العائد القابل للتوزيع",row.Distributable);
            Line("توزيع الاستحقاقات قبل المقاصة",true);
            Amount("استحقاق الملكية الخاصة",row.PrivateRight);
            Amount("استحقاق حق المناصفة",row.HalfRight);
            Amount("إجمالي استحقاق المالك",row.PrivateRight+row.HalfRight);
            Amount("استحقاق الشريك",row.PartnerRight);
            Line("الذمم المدينة والتحصيل (الوضع الحالي للفاتورة)",true);
            Amount("إجمالي المقبوض حتى وقت التصدير",d.Invoice.AmountPaid);
            Amount("الرصيد المستحق حتى وقت التصدير",d.Invoice.AmountDue);
            if(single)CollectionLines("سجل قبض الفاتورة حسب تاريخ القبض");
            if(!string.IsNullOrWhiteSpace(i.Notes)){Line("ملاحظات الفاتورة",true);Line(Safe(i.Notes));}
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
                Line(Date(entry.Day)+" — "+Safe(entry.Reference),true);
                Line(Safe(entry.Memo));
                if(entry.Movement is { } movement){
                    Amount("المبلغ الأصلي",movement.Amount);
                    Line("مصدر التمويل / المستفيد: "+Safe(movement.FundingSource));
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
        await LocalArchive.StagePdfAsync(path);
        return path;
#else
        throw new PlatformNotSupportedException();
#endif
    }
}
