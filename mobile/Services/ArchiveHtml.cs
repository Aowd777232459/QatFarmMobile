using System.Net;
using System.Text;

namespace QatFarm.Mobile.Services;

public static class ArchiveHtml
{
    private static string H(string value)=>WebUtility.HtmlEncode(value);

    public static string Render(ArchiveReport report)
    {
        var b=new StringBuilder("<!doctype html><html lang='ar' dir='rtl'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>");
        b.Append("<meta http-equiv='Content-Security-Policy' content=\"default-src 'none';style-src 'unsafe-inline'\"><title>عواد سوفت · ")
            .Append(report.Title).Append(" · ").Append(report.Period).Append("</title><style>").Append(Style)
            .Append("</style></head><body><main><header>").Append(Logo)
            .Append("<div><strong>عواد سوفت</strong> <span dir='ltr'>Awad Soft</span></div></header><div class='hero'><h1>")
            .Append(report.Title).Append("</h1><p>").Append(report.Period).Append(" &nbsp; · &nbsp; توقيت اليمن</p></div>")
            .Append("<section class='stats'>");
        void Stat(int n,string label)=>b.Append("<div><b>").Append(n).Append("</b>").Append(label).Append("</div>");
        Stat(report.Added,"إضافة");Stat(report.Changed,"تعديل أو إعادة");Stat(report.Deleted,"حذف");Stat(report.Initial,"أرشفة أولية");
        b.Append("</section><section class='records'>");
        if(report.Initial!=0)b.Append("<p class='hint'>الأرشفة الأولية توثّق البيانات الموجودة عند بدء السجل. لا تؤثر في الأرصدة.</p>");
        if(report.Imported!=0)b.Append("<p class='hint'>عدد السجلات المستوردة من ملفات سابقة ").Append(report.Imported).Append("، وهي للقراءة فقط.</p>");
        foreach(var group in report.Lines.GroupBy(x=>x.Time.Date))
        {
            b.Append("<div class='bar'><h2>").Append(report.Monthly?ArchiveReport.DayLabel(group.Key):"تفاصيل السجل")
                .Append("</h2><span>عدد السجلات &nbsp; ").Append(group.Count()).Append("</span></div>");
            foreach(var line in group)
            {
                b.Append("<article><div class='top'><span class='badge ").Append(line.Action).Append("'>").Append(line.Verb)
                    .Append("</span>").Append(line.Imported?"<span class='import'>مستورد</span>":"")
                    .Append("<time>").Append(line.Clock).Append("</time></div><p class='group'>").Append(H(line.Group))
                    .Append("</p><h3><bdi>").Append(H(line.Subject)).Append("</bdi></h3><dl>");
                foreach(var field in line.Fields)
                {
                    b.Append("<div><dt>").Append(H(field.Name)).Append("</dt><dd>");
                    if(field.Previous is not null)b.Append("<small>سابقًا &nbsp; <bdi>").Append(H(field.Previous)).Append("</bdi></small>الآن &nbsp; ");
                    b.Append("<bdi>").Append(H(field.Value)).Append("</bdi></dd></div>");
                }
                b.Append("</dl><details><summary>مرجع السجل &nbsp; <bdi>").Append(H(line.Reference[..8].ToUpperInvariant()))
                    .Append("</bdi></summary><code>").Append(H(line.Reference)).Append("</code></details></article>");
            }
        }
        return b.Append("</section><footer>عواد سوفت &nbsp; · &nbsp; أرشيف المزرعة &nbsp; · &nbsp; نسخة للقراءة</footer></main></body></html>").ToString();
    }

    private const string Logo="""
    <svg width="45" height="45" viewBox="0 0 512 512" aria-hidden="true">
    <g fill="none" stroke="#edcc85" stroke-width="18" stroke-linecap="round" stroke-linejoin="round">
    <path d="M99 230 Q180 226 256 274 Q332 226 413 230 V370 Q325 367 256 413 Q187 367 99 370Z"/>
    <path d="M256 404 V237 M145 286 Q180 289 212 306 M145 325 Q180 327 212 344 M367 286 Q332 289 300 306 M367 325 Q332 327 300 344"/>
    </g><path fill="#f6d18a" d="M246 230 Q234 100 382 83 Q365 226 246 230 M230 232 Q126 224 118 133 Q218 136 230 232"/></svg>
    """;
    private const string Style="""
    *{box-sizing:border-box}body{margin:0;background:#eceae5;color:#232629;font:16px/1.7 "Noto Sans Arabic",Tahoma,Arial,sans-serif}
    main{max-width:850px;background:#f8f7f3;margin:20px auto;border-radius:18px;overflow:hidden;box-shadow:0 5px 22px #2326290d}
    header,.hero{background:#202429;color:white;padding:16px 5%}header{display:flex;gap:9px;align-items:center;border-bottom:1px solid #ffffff18}
    header strong{color:#efcb80;font-size:20px}header span{font-size:14px;border-right:1px solid #9f8c64;padding-right:13px;margin-right:10px;color:#e8d6af}
    h1,h2,h3,p,dd,dl{margin:0}h1{font-size:clamp(22px,4.5vw,31px)}.hero{padding-block:22px 27px;border-bottom:4px solid #d0a755}.hero p{font-size:15px;color:#f4da9f}
    .stats{background:white;display:grid;grid-template-columns:repeat(4,1fr);padding:18px 0;border-bottom:1px solid #e4dece}
    .stats div{font-size:14px;text-align:center;color:#595854}.stats div+div{border-right:1px solid #e6e1d5}
    .stats b{display:block;font-size:24px;line-height:1.35;color:#242a32}.stats div:last-child b{color:#896121}
    .records{padding:18px 5%}.hint{font-size:14px;color:#605438;border-right:3px solid #bf963e;padding-right:12px;margin:4px 0 11px}
    .bar,.top{display:flex;align-items:center;gap:9px}.bar{justify-content:space-between;margin:20px 0 10px;break-after:avoid}
    .bar span,time,.import{color:#656665;font-size:14px}time{margin-right:auto}h2{font-size:18px}
    article{background:white;border:1px solid #e2dccd;border-radius:14px;padding:19px 22px;margin:0 0 15px;overflow-wrap:anywhere;break-inside:avoid}
    .badge{padding:3px 12px;background:#f7eedc;color:#775210;font-size:14px;font-weight:bold;border-radius:25px}
    .DELETE{background:#ffeded;color:#942e29}.INSERT,.RESTORE{background:#e1f3e9;color:#246040}.UPDATE{background:#e6eefc;color:#30557a}
    .group{color:#745827;font-size:15px;margin-top:12px}h3{font-size:22px;margin:0 0 12px}
    dl>div{display:grid;grid-template-columns:34% minmax(0,1fr);gap:8px;border-top:1px solid #e9e5dc;padding:9px 0;break-inside:avoid}
    dt{color:#6b6c6d}dd{text-align:left;font-weight:bold}small{display:block;color:#727272;font-weight:normal}
    details{font-size:13px;color:#686969;margin-top:8px}summary{cursor:pointer}code{display:block;text-align:left;direction:ltr}
    footer{font-size:13px;color:#696968;text-align:center;border-top:1px solid #dfdbcf;padding:16px}
    @media(max-width:860px){main{margin:0;border-radius:0}.records{padding:15px 4%}article{padding:15px}body{font-size:15px}}
    @media(max-width:480px){.stats div{font-size:12px}.stats b{font-size:21px}.bar span,.hint{font-size:13px}}
    @page{size:A4;margin:14mm}
    @media print{*{print-color-adjust:exact;-webkit-print-color-adjust:exact}body{font-size:11pt}body,main{background:white;box-shadow:none}main{margin:0;overflow:visible;border-radius:0}.records{padding:0}.stats{padding:12px 0}article{border-radius:7px;padding:12px 18px}dl>div{padding:5px 0}details{display:block}details summary{list-style:none}.top,h3,.group{break-after:avoid}}
    """;
}
