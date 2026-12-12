#if ANDROID
using Canvas=Android.Graphics.Canvas;
using Paint=Android.Graphics.Paint;
using Typeface=Android.Graphics.Typeface;
using TextPaint=Android.Text.TextPaint;
using StaticLayout=Android.Text.StaticLayout;
using Layout=Android.Text.Layout;
using TextDirectionHeuristics=Android.Text.TextDirectionHeuristics;
using Microsoft.Maui.Storage;
using System.Collections.Concurrent;

namespace QatFarm.Mobile.Services;

// Use Android's bidirectional text layout for mixed Arabic, references and
// amounts. Paint alignment alone is not a paragraph direction setting.
internal static class PdfArabicText
{
    private static readonly ConcurrentDictionary<string,Typeface> Fonts=new();

    public static Typeface Font(bool bold)
    {
        var family=Preferences.Default.Get("awad.font","sans") switch
        {
            "kufi"=>"NotoKufiArabic",
            "naskh"=>"NotoNaskhArabic",
            _=>"NotoSansArabic"
        };
        var name=family+(bold?"-Bold.ttf":"-Regular.ttf");
        return Fonts.GetOrAdd(name,key=>Typeface.CreateFromAsset(Android.App.Application.Context.Assets,"wwwroot/fonts/"+key)
            ?? throw new InvalidOperationException("تعذر تحميل الخط العربي للتقرير."));
    }

    private static bool IsRightToLeft(string text) =>
        Android.Text.ITextDirectionHeuristicExtensions.IsRtl(TextDirectionHeuristics.FirststrongLtr!,text,0,text.Length);

    // Resolve direction before wrapping. A continuation that starts with digits
    // or punctuation must keep the direction of its original paragraph, even
    // when it moves onto a new page. Numbers/dates without strong letters use LTR.
    public static IEnumerable<(string Text,bool RightToLeft)> Wrap(string text,Func<string,float> measure,float width)
    {
        foreach(var paragraph in text.Split('\n'))
        {
            var rightToLeft=IsRightToLeft(paragraph);
            foreach(var line in PdfLines.Wrap(paragraph,measure,width))
                yield return (line,rightToLeft);
        }
    }

    public static void Draw(Canvas canvas,string text,float x,float baseline,Paint paint,bool? rightToLeft=null)
    {
        if(text.Length==0)return;
        var rtl=rightToLeft??IsRightToLeft(text);
        var alignment=paint.TextAlign;
        using var textPaint=new TextPaint(paint);
        textPaint.TextAlign=Paint.Align.Left;
        var width=Math.Max(1,(int)Math.Ceiling(paint.MeasureText(text))+2);
        using var layout=StaticLayout.Builder.Obtain(text,0,text.Length,textPaint,width)
            .SetTextDirection(rtl?TextDirectionHeuristics.Rtl!:TextDirectionHeuristics.Ltr!)!
            .SetAlignment(alignment==Paint.Align.Center?Layout.Alignment.AlignCenter!:
                (alignment==Paint.Align.Right)==rtl?Layout.Alignment.AlignNormal!:Layout.Alignment.AlignOpposite!)!
            .SetIncludePad(false)!
            .SetMaxLines(1)!
            .Build()!;
        var left=alignment==Paint.Align.Right?x-width:alignment==Paint.Align.Center?x-width/2f:x;
        canvas.Save();
        try
        {
            canvas.Translate(left,baseline-layout.GetLineBaseline(0));
            layout.Draw(canvas);
        }
        finally {canvas.Restore();}
    }
}
#endif
