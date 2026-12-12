using System.Globalization;

namespace QatFarm.Mobile.Services;

public static class PdfLines
{
    public static string Fit(string text, Func<string,float> measure, float width)
    {
        if(measure(text)<=width)return text;
        return Wrap(text,measure,width-measure("…")).FirstOrDefault()+"…";
    }

    // Measure glyphs and split long references only between Unicode text elements.
    public static IEnumerable<string> Wrap(string text, Func<string,float> measure, float width)
    {
        foreach(var paragraph in text.Split('\n'))
        {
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
