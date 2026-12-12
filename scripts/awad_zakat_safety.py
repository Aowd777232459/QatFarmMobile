#!/usr/bin/env python3
"""Make payment confirmation and its audit record one single, guarded transaction."""
import pathlib
import sys

path = pathlib.Path(sys.argv[1]) / 'Services/QatFarmService.cs'
source = path.read_text(encoding='utf-8')
start = source.index('    public async Task ConfirmZakatPaidAsync(long id, string? reference)')
end = source.index('    public async Task<List<InvoiceListRow>> GetPendingZakatAsync()', start)
source = source[:start] + '''    public async Task ConfirmZakatPaidAsync(long id, string? reference)
    {
        var actor = _session.CurrentUser;
        if (!_session.CanRecordPayments || actor is null)
            throw new InvalidOperationException("تأكيد الزكاة متاح للمدير أو المحاسب.");
        var db = await DbAsync();
        if (!_session.CanRecordPayments || _session.CurrentUser?.Id != actor.Id)
            throw new InvalidOperationException("انتهت جلسة المستخدم الحالية.");
        var cleanReference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
        if (cleanReference?.Length > 100)
            throw new InvalidOperationException("رقم مرجع دفع الزكاة أطول من الحد المسموح.");

        await db.RunInTransactionAsync(tx =>
        {
            var entry = tx.Find<SalesInvoice>(id);
            if (entry is null || entry.IsDeleted || entry.Status != InvoiceStatus.Posted)
                throw new InvalidOperationException("الفاتورة غير موجودة أو غير مرحلة.");
            if (entry.ZakatStatus != ZakatPaymentStatus.Pending || entry.ZakatAmount <= 0m)
                throw new InvalidOperationException("لا توجد زكاة معلقة لهذه الفاتورة.");
            var before = JsonSerializer.Serialize(entry);
            var now = DateTime.Now;
            entry.ZakatStatus = ZakatPaymentStatus.Paid;
            entry.ZakatPaidAt = now;
            entry.ZakatPaymentReference = cleanReference;
            entry.UpdatedAt = now;
            tx.Update(entry);
            tx.Insert(new AuditLog
            {
                UserId = actor.Id, UserName = actor.FullName, Action = "تأكيد دفع الزكاة",
                EntityName = nameof(SalesInvoice), EntityId = id.ToString(),
                OldValues = before, NewValues = JsonSerializer.Serialize(entry), ActionDate = now
            });
        });
    }

''' + source[end:]
path.write_text(source, encoding='utf-8')
