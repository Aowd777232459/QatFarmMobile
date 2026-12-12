namespace QatFarm.Mobile.Services;

// Calendar dates keep the reminder near 09:00 local time across timezone and
// daylight-saving changes. Rebooting must not postpone a weekly/monthly debt.
public static class ZakatSchedule
{
    public static bool IsInterval(int days) => days is 1 or 7 or 30;

    public static DateTime First(DateTime now,int days)
    {
        if(!IsInterval(days))throw new ArgumentOutOfRangeException(nameof(days));
        return now.Date.AddDays(days).AddHours(9);
    }

    public static DateTime Following(DateTime due,DateTime now,int days)
    {
        if(!IsInterval(days))throw new ArgumentOutOfRangeException(nameof(days));
        var next=due.Date.AddHours(9);
        if(next>now)return next;
        var periods=Math.Max(1,(now.Date-next.Date).Days/days);
        next=next.AddDays((long)periods*days);
        if(next<=now)next=next.AddDays(days);
        return next;
    }
}
