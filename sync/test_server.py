import tempfile
import unittest
from pathlib import Path
from server import init,store,listing,handler

class SalesRegisterTests(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory()
        self.db=str(Path(self.tmp.name)/"sales.sqlite")
        init(self.db)
        self.sale={"number":"INV-1","origin":"a"*32,"farm":"المزرعة الأولى","date":"2026-12-07","status":"Posted","gross":"100000","expenses":"20000","zakat":"4000","net":"76000","paid":"60000","due":"40000"}
    def tearDown(self): self.tmp.cleanup()
    def test_repeat_and_revision(self):
        self.assertEqual(store(self.db,self.sale),(200,{"revision":1}))
        self.assertEqual(store(self.db,self.sale),(200,{"revision":1}))
        self.assertEqual(store(self.db,self.sale|{"status":"Cancelled"}),(200,{"revision":2}))
        self.assertEqual(len(listing(self.db)),1)
        self.assertEqual(listing(self.db)[0]["status"],"Cancelled")
    def test_other_device_cannot_overwrite(self):
        store(self.db,self.sale)
        self.assertEqual(store(self.db,self.sale|{"origin":"b"*32})[0],409)
        self.assertEqual(listing(self.db)[0]["origin"],"a"*32)
    def test_reject_unbalanced(self):
        with self.assertRaises(ValueError): store(self.db,self.sale|{"net":"99000"})
        self.assertEqual(listing(self.db),[])
    def test_different_invoices_and_farms(self):
        store(self.db,self.sale)
        store(self.db,self.sale|{"number":"INV-2","origin":"b"*32,"farm":"المزرعة الثانية"})
        self.assertEqual({x["farm"] for x in listing(self.db)},{"المزرعة الأولى","المزرعة الثانية"})
    def test_read_token_cannot_write(self):
        h=object.__new__(handler(self.db,"r"*32,"w"*32))
        h.headers={"Authorization":"Bearer "+"r"*32}
        self.assertTrue(h.authorized());self.assertFalse(h.authorized(True))
        h.headers={"Authorization":"Bearer "+"w"*32}
        self.assertTrue(h.authorized(True))
if __name__=="__main__":unittest.main()
