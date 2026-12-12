using QatFarm.Mobile.Models;
using QatFarm.Mobile.Services;

static void Equal<T>(T expected,T actual,string context)
{
    if(!EqualityComparer<T>.Default.Equals(expected,actual))
        throw new Exception($"{context}: expected {expected}, got {actual}");
}
var jan = new DateTime(2026,1,1);
var janEnd = jan.AddMonths(1).AddDays(-1);
var feb = jan.AddMonths(1);
var invoice = new SalesInvoice{Id=1,FarmId=4,CustomerId=9,InvoiceDate=jan.AddDays(7),InvoiceNumber="S-1",GrossAmount=100000,AmountPaid=40000};
var janReceipt = new CustomerPayment{Id=11,CustomerId=9,SalesInvoiceId=1,Amount=25000,PaymentDate=janEnd.AddHours(23)};
var secondFarm = new SalesInvoice{Id=2,FarmId=5,CustomerId=9,InvoiceDate=jan,InvoiceNumber="S-2",GrossAmount=8000,AmountPaid=8000};
var unallocated = new CustomerPayment{Id=12,CustomerId=9,Amount=300,PaymentDate=jan};
var receipts = new List<CustomerPayment>{janReceipt,unallocated};
var invoices = new[]{invoice,secondFarm};
var janInitial = AnalyticalCollections.Build(invoices,receipts,4,jan,janEnd);
Equal(40000m,janInitial.Total,"initial January cash");
Equal(2,janInitial.Items.Count,"initial receipt plus linked receipt");
receipts.Add(new(){Id=13,CustomerId=9,SalesInvoiceId=1,Amount=10000,PaymentDate=feb});
invoice.AmountPaid += 10000;
Equal(40000m,AnalyticalCollections.Build(invoices,receipts,4,jan,janEnd).Total,"later February receipt must not rewrite January cash");
Equal(10000m,AnalyticalCollections.Build(invoices,receipts,4,feb,feb.AddMonths(1).AddDays(-1)).Total,"February cash includes January invoice");
Equal(8000m,AnalyticalCollections.Build(invoices,receipts,5,jan,janEnd).Total,"farm isolation");
invoice.Status = InvoiceStatus.Cancelled;
Equal(0m,AnalyticalCollections.Build(invoices,receipts,4,jan,janEnd).Total,"cancelled invoice excluded");
invoice.Status = InvoiceStatus.Posted;
receipts.Add(new(){Id=14,CustomerId=123,SalesInvoiceId=1,Amount=8,PaymentDate=janEnd});
var invalid=AnalyticalCollections.Build(invoices,receipts,4,jan,janEnd);
Equal("S-1",invalid.UnreconciledInvoices.Single(),"wrong-customer legacy receipt flagged");
Equal(25000m,invalid.Total,"do not infer initial cash from inconsistent linked records");
receipts.RemoveAt(receipts.Count-1);
receipts.Add(new(){Id=15,CustomerId=9,SalesInvoiceId=1,Amount=123,PaymentDate=jan,IsDeleted=true});
Equal(40000m,AnalyticalCollections.Build(invoices,receipts,4,jan,janEnd).Total,"deleted receipt is ignored");
receipts.Add(new(){Id=16,CustomerId=9,SalesInvoiceId=1,Amount=5000,PaymentDate=feb.AddDays(2)});
invoice.AmountPaid+=5000;
var febUpdated=AnalyticalCollections.Build(invoices,receipts,4,feb,feb.AddMonths(1).AddDays(-1));
Equal(15000m,febUpdated.Total,"two later receipts counted separately in February");
Equal(2,febUpdated.Items.Count,"receipt entries are not collapsed");
Equal(40000m,AnalyticalCollections.Build(invoices,receipts,4,jan,janEnd).Total,"January stable after second February receipt");
Console.WriteLine("PDF cash projection: 11 assertions passed");
