namespace QatFarm.Mobile.Models;
public enum InvoiceStatus { Draft, Posted, Cancelled }
public sealed class SalesInvoice
{
    public long Id, FarmId;
    public long? CustomerId;
    public bool IsDeleted;
    public InvoiceStatus Status = InvoiceStatus.Posted;
    public DateTime InvoiceDate;
    public decimal AmountPaid, GrossAmount;
    public string InvoiceNumber = "";
}
public sealed class CustomerPayment
{
    public long Id, CustomerId;
    public long? SalesInvoiceId;
    public bool IsDeleted;
    public DateTime PaymentDate;
    public decimal Amount;
    public string? ReferenceNumber;
}
