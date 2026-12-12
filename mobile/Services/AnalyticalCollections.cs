using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

public sealed record AnalyticalCollection(long InvoiceId, string InvoiceNumber, DateTime Day, decimal Amount, string Reference);
public sealed record AnalyticalCollectionReport(IReadOnlyList<AnalyticalCollection> Items, IReadOnlyList<string> UnreconciledInvoices)
{
    public decimal Total => Items.Sum(x => x.Amount);
}

public static class AnalyticalCollections
{
    // AmountPaid is the current aggregated invoice figure. Subtract *all* linked receipts
    // before attributing any opening collection to the invoice date, including receipts
    // recorded after the reporting period. Then filter the individual cash events by date.
    public static AnalyticalCollectionReport Build(IEnumerable<SalesInvoice> source,
        IEnumerable<CustomerPayment> payments, long farmId, DateTime from, DateTime to)
    {
        from = from.Date;
        to = to.Date;
        var receipts = payments.Where(x => !x.IsDeleted && x.SalesInvoiceId.HasValue)
            .ToLookup(x => x.SalesInvoiceId!.Value);
        var events = new List<AnalyticalCollection>();
        var issues = new List<string>();
        foreach (var invoice in source.Where(x => x.FarmId == farmId && !x.IsDeleted &&
            x.Status == InvoiceStatus.Posted && x.InvoiceDate.Date <= to))
        {
            var linked = receipts[invoice.Id].ToList();
            var valid = linked.Where(x => invoice.CustomerId == x.CustomerId && x.Amount > 0 &&
                x.PaymentDate.Date >= invoice.InvoiceDate.Date).ToList();
            var initial = invoice.AmountPaid - valid.Sum(x => x.Amount);
            if (initial < 0 || invoice.AmountPaid > invoice.GrossAmount || linked.Count != valid.Count)
                issues.Add(invoice.InvoiceNumber);
            else if (initial > 0 && invoice.InvoiceDate.Date >= from)
                events.Add(new(invoice.Id, invoice.InvoiceNumber, invoice.InvoiceDate.Date, initial, "مقبوض مسجل عند البيع"));
            foreach (var payment in valid.Where(x => x.PaymentDate.Date >= from && x.PaymentDate.Date <= to))
                events.Add(new(invoice.Id, invoice.InvoiceNumber, payment.PaymentDate.Date, payment.Amount,
                    string.IsNullOrWhiteSpace(payment.ReferenceNumber) ? "سند قبض رقم " + payment.Id : payment.ReferenceNumber));
        }
        return new(events.OrderBy(x => x.Day).ThenBy(x => x.InvoiceId).ThenBy(x => x.Reference, StringComparer.Ordinal).ToArray(),
            issues.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }
}
