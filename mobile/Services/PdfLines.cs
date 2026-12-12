using System.Globalization;

namespace QatFarm.Mobile.Services;

public static class PdfLines
{
    public static string Fit(string text, Func<string,float> measure, float width)
    {
        if(width<0 || !float.IsFinite(width))throw new ArgumentOutOfRangeException(nameof(width));
        if(measure(text)<=width)return text;
        if(measure("…")>width)return "";
        var prefix="";
        var elements=StringInfo.GetTextElementEnumerator(text);
        while(elements.MoveNext())
        {
            var next=prefix+elements.GetTextElement();
            if(measure(next+"…")>width)break;
            prefix=next;
        }
        return prefix.TrimEnd()+"…";
    }

    // Measure glyphs and split long references only between Unicode text elements.
    public static IEnumerable<string> Wrap(string text, Func<string,float> measure, float width)
    {
        if(width<=0 || !float.IsFinite(width))throw new ArgumentOutOfRangeException(nameof(width));
        foreach(var paragraph in text.Split('\n'))
        {
            if(string.IsNullOrWhiteSpace(paragraph)){yield return "";continue;}
            var line="";
            foreach(var word in paragraph.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries))
            {
                var next=line.Length==0?word:line+" "+word;
                if(measure(next)<=width){line=next;continue;}
                if(line.Length>0) yield return line;
                line="";
                var elements=StringInfo.GetTextElementEnumerator(word);
                while(elements.MoveNext())
                {
                    var part=elements.GetTextElement();
                    if(line.Length>0 && measure(line+part)>width){yield return line;line="";}
                    line+=part;
                }
            }
            if(line.Length>0)yield return line;
        }
    }
}
