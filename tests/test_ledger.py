"""Exercise the Android journal query against SQLite using sqlite-net tick dates."""
from pathlib import Path
import sqlite3
import unittest

SQL = (Path(__file__).resolve().parents[1] / "mobile/Services/Ledger.cs").read_text().split('"""')[1]


class LedgerTest(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.db.executescript("""
        CREATE TABLE Customers(CreatedAt,Name,OpeningBalance,IsDeleted);
        CREATE TABLE SalesInvoices(Id,InvoiceNumber,InvoiceDate,GrossAmount,AmountPaid,PaymentMethod,
          TotalExpenses,ZakatAmount,ZakatStatus,ZakatPaidAt,IsDeleted,Status);
        CREATE TABLE CustomerPayments(Id,PaymentDate,Amount,PaymentMethod,SalesInvoiceId,IsDeleted);
        CREATE TABLE CultivationExpenses(Id,ExpenseDate,Amount,PaidAmount,IsDeleted);
        CREATE TABLE CultivationDebtPayments(Id,PaymentDate,Amount,PaymentMethod,CultivationExpenseId,IsDeleted);
        CREATE TABLE LedgerVouchers(Day,Memo,Debit,Credit,Cents);
        INSERT INTO Customers VALUES(1,'A',-10,0);
        INSERT INTO SalesInvoices VALUES(1,'S1',2,1000,500,0,10,50,1,5,0,1),
          (2,'void',2,10000,555,0,99,500,0,NULL,0,2);
        INSERT INTO CustomerPayments VALUES(1,3,200,1,1,0),(2,4,20,0,NULL,0);
        INSERT INTO CultivationExpenses VALUES(1,2,100,60,0);
        INSERT INTO CultivationDebtPayments VALUES(1,4,40,1,1,0);
        INSERT INTO LedgerVouchers VALUES(1,'capital','101','301',10000);
        """)

    def balances(self, cutoff):
        totals = {}
        for day, memo, dr, cr, cents in self.db.execute(SQL, (cutoff,)):
            self.assertGreater(cents, 0)
            totals[dr] = totals.get(dr, 0) + cents
            totals[cr] = totals.get(cr, 0) - cents
        self.assertEqual(sum(totals.values()), 0)
        return totals

    def test_invoice_and_debt_payments_recognized_once_on_payment_date(self):
        early = self.balances(3)
        self.assertEqual((early["110"], early["201"], early["202"]), (69000, -8000, -5000))
        final = self.balances(6)
        self.assertEqual((final["110"], final["201"], final["202"]), (47000, -4000, 0))
        self.assertEqual((final["101"], final["102"], final["401"]), (34000, 16000, -100000))
        self.assertEqual(sum(final[a] for a in ["401","501","502","503"]), -84000)

    def test_financial_position_and_running_customer_balance(self):
        totals = self.balances(6)
        assets = sum(v for k,v in totals.items() if k.startswith("1"))
        liabilities = -sum(v for k,v in totals.items() if k.startswith("2"))
        equity = -sum(v for k,v in totals.items() if k.startswith(("3","4","5")))
        self.assertEqual(assets, liabilities + equity)
        self.assertEqual((assets, liabilities, equity), (97000,4000,93000))
        opening = self.balances(3).get("110",0)
        running = opening
        for day, memo, dr, cr, cents in self.db.execute(SQL,(6,)):
            if day >= 3:
                running += (cents if dr=="110" else 0)-(cents if cr=="110" else 0)
        self.assertEqual(running,totals["110"])


if __name__ == "__main__":
    unittest.main()
