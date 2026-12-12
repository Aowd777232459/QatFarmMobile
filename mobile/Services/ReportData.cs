using QatFarm.Mobile.Models;

namespace QatFarm.Mobile.Services;

// A report receives a complete detached snapshot. PDF rendering never waits for
// additional database reads after printing a header or its financial totals.
public sealed record InvoiceReportData(
    SalesInvoice Invoice, Farm Farm, Customer? Customer,
    List<SalesInvoiceItem> Items, List<InvoiceExpense> Expenses,
    Dictionary<long,string> QatTypes, Dictionary<long,string> ExpenseTypes,
    List<CustomerPayment> Receipts);

public sealed record AnnualReportData(
    AnnualFinanceSummary Summary, List<InvoiceReportData> Invoices,
    List<CultivationExpenseRow> CultivationRows, List<CultivationDebtPayment> DebtPayments);

public sealed record AnalyticalReportData(
    string FarmName,DateTime From,DateTime To,FarmSettlementPolicy Policy,List<SettlementLine> Rows,
    decimal Opening,decimal NewLoss,decimal Closing,AnalyticalCollectionReport Collections,
    List<PartnerEntry> AllPartner,List<PartnerEntry> PartnerRows,decimal PartnerOpening,decimal PartnerClosing,
    Dictionary<long,InvoiceReportData> Invoices,bool Single);
