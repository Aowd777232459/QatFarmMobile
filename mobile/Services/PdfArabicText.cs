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

    private static Layout.Alignment Alignment(Paint.Align? alignment,bool rtl) =>
        alignment==Paint.Align.Center?Layout.Alignment.AlignCenter!:
        (alignment==Paint.Align.Right)==rtl?Layout.Alignment.AlignNormal!:Layout.Alignment.AlignOpposite!;

    public static TextLines CreateLines(string text,Paint paint,float width) => new(text,paint,width);

    // Keep the original paragraph's bidi runs and shaping, including a long
    // Latin reference following an Arabic label. Relaying only its base direction
    // to independent fragments loses the context of numeric-leading fragments.
    public sealed class TextLines : IDisposable
    {
        private readonly TextPaint _paint;
        private readonly Paint.Align? _alignment;
        private readonly int _width;
        private readonly List<StaticLayout> _layouts=[];
        private readonly List<(StaticLayout Layout,int Line)> _lines=[];

        internal TextLines(string text,Paint paint,float width)
        {
            if(width<=0 || !float.IsFinite(width))throw new ArgumentOutOfRangeException(nameof(width));
            _width=Math.Max(1,(int)Math.Floor(width));
            _alignment=paint.TextAlign;
            _paint=new TextPaint(paint){TextAlign=Paint.Align.Left};
            try
            {
                foreach(var paragraph in text.Split('\n'))
                {
                    var rtl=IsRightToLeft(paragraph);
                    var layout=StaticLayout.Builder.Obtain(paragraph,0,paragraph.Length,_paint,_width)
                        .SetTextDirection(rtl?TextDirectionHeuristics.Rtl!:TextDirectionHeuristics.Ltr!)!
                        .SetAlignment(Alignment(_alignment,rtl))!
                        .SetIncludePad(true)!
                        .SetLineSpacing(2,1)!
                        .Build()!;
                    _layouts.Add(layout);
                    for(var line=0;line<layout.LineCount;line++)_lines.Add((layout,line));
                }
            }
            catch {Dispose();throw;}
        }

        public int Count=>_lines.Count;
        public int Height(int index)
        {
            var (layout,line)=_lines[index];
            return layout.GetLineBottom(line)-layout.GetLineTop(line);
        }
        public int MaximumHeight=>Enumerable.Range(0,Count).Max(Height);

        public void DrawLine(Canvas canvas,int index,float x,float top)
        {
            var (layout,line)=_lines[index];
            var sourceTop=layout.GetLineTop(line);
            var sourceBottom=layout.GetLineBottom(line);
            var left=_alignment==Paint.Align.Right?x-_width:_alignment==Paint.Align.Center?x-_width/2f:x;
            // Layout.Draw selects lines from the canvas clip. Stop within the
            // added two-point line-spacing gutter so its inclusive bottom lookup
            // cannot draw the next line into PDF extraction. No glyph is cropped.
            var clipBottom=sourceBottom-(line+1<layout.LineCount?1:0);
            canvas.Save();
            try
            {
                canvas.Translate(left,top-sourceTop);
                canvas.ClipRect(-1,sourceTop,_width+1,clipBottom);
                layout.Draw(canvas);
            }
            finally {canvas.Restore();}
        }

        public void Dispose()
        {
            foreach(var layout in _layouts)layout.Dispose();
            _layouts.Clear();
            _lines.Clear();
            _paint.Dispose();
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
            .SetAlignment(Alignment(alignment,rtl))!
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
