import tempfile
import unittest
from pathlib import Path
from server import init,store,listing,handler

class RegisterFixture(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory()
        self.db=str(Path(self.tmp.name)/"sales.sqlite")
        init(self.db)
        self.sale={"number":"INV-1","origin":"a"*32,"farm":"المزرعة الأولى","date":"2026-12-07","status":"Posted","gross":"100000","expenses":"20000","zakat":"4000","net":"76000","paid":"60000","due":"40000"}
    def tearDown(self): self.tmp.cleanup()

class SalesRegisterTests(RegisterFixture):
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

class SecureRegisterTests(RegisterFixture):
    def test_v2_identity_and_cas_legacy_cannot_downgrade(self):
        a,b="a"*64,"b"*64
        self.assertEqual(store(self.db,self.sale,device=a,expected=0),(200,{"revision":1}))
        collected=self.sale|{"paid":"70000","due":"30000"}
        self.assertEqual(store(self.db,collected,device=a,expected=1),(200,{"revision":2}))
        self.assertEqual(store(self.db,collected,device=a,expected=1),(200,{"revision":2}))  # response lost
        self.assertEqual(store(self.db,self.sale,device=a,expected=1)[0],409) # old backup
        self.assertEqual(store(self.db,collected,device=b,expected=2)[0],409) # new install lacks credential
        self.assertEqual(store(self.db,self.sale)[0],409)
        self.assertNotIn("origin",listing(self.db,version=2)[0])
        self.assertEqual(listing(self.db,version=2)[0]["paid"],"70000.00")

    def test_legacy_promotion_never_accepts_changed_value_on_first_sight(self):
        self.assertEqual(store(self.db,self.sale)[0],200)
        new=self.sale|{"status":"Cancelled"}
        self.assertEqual(store(self.db,new,device="a"*64,expected=0)[0],409)
        self.assertEqual(store(self.db,self.sale,device="a"*64,expected=0)[0],200)
        self.assertEqual(store(self.db,new,device="a"*64,expected=1)[0],200)

    def test_v2_two_authenticated_tls_clients(self):
        import json, shutil, ssl, subprocess, threading, urllib.request
        from http.server import ThreadingHTTPServer
        from urllib.error import HTTPError
        if not shutil.which("openssl"): self.skipTest("OpenSSL unavailable")
        cert=Path(self.tmp.name)/"cert.pem"; key=Path(self.tmp.name)/"key.pem"
        subprocess.run(["openssl","req","-x509","-newkey","rsa:2048","-nodes","-days","1",
            "-subj","/CN=localhost","-addext","subjectAltName=DNS:localhost",
            "-keyout",str(key),"-out",str(cert)],check=True,capture_output=True)
        server=ThreadingHTTPServer(("127.0.0.1",0),handler(self.db,"r"*32,"w"*32))
        tls=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); tls.load_cert_chain(cert,key)
        server.socket=tls.wrap_socket(server.socket,server_side=True)
        t=threading.Thread(target=server.serve_forever,daemon=True);t.start()
        context=ssl.create_default_context(cafile=str(cert))
        url=f"https://localhost:{server.server_port}/v2/sales"
        def request(token,method="GET",body=None,secret="a"*64,route=None):
            r=urllib.request.Request(route or url,method=method,data=json.dumps(body).encode() if body else None,
                headers={"Authorization":"Bearer "+token,"X-Awad-Device":secret})
            try:
                with urllib.request.urlopen(r,context=context,timeout=4) as resp:
                    return resp.status,json.load(resp)
            except HTTPError as exc:
                with exc:
                    return exc.code,json.load(exc)
        try:
            self.assertEqual(request("r"*32,"PUT",self.sale|{"expectedRevision":0})[0],401)
            self.assertEqual(request("w"*32,"PUT",self.sale,route=url.replace("/v2/","/v1/"))[0],404)
            self.assertEqual(request("w"*32,"PUT",self.sale|{"expectedRevision":0})[0],200)
            self.assertEqual(request("r"*32)[1][0]["due"],"40000.00")
            changed=self.sale|{"paid":"70000","due":"30000","expectedRevision":1}
            self.assertEqual(request("w"*32,"PUT",changed)[0],200)
            self.assertEqual(request("r"*32)[1][0]["due"],"30000.00")
            self.assertEqual(request("w"*32,"PUT",changed|{"status":"Cancelled","expectedRevision":2})[0],200)
            status=request("r"*32)[1][0]
            self.assertEqual((status["status"],status["revision"]),("Cancelled",3))
            self.assertNotIn("device_hash",status)
            self.assertNotIn("origin",request("r"*32,route=url.replace("/v2/","/v1/"))[1][0])
            self.assertEqual(request("w"*32,"PUT",changed|{"expectedRevision":3},secret="b"*64)[0],409)
            self.assertEqual(request("")[0],401)
        finally:
            server.shutdown();server.server_close();t.join(timeout=2)

class LocalOutboxTests(unittest.TestCase):
    def test_invoice_transaction_commit_offline_reopen_and_latest_change(self):
        """Exercise the exact SQLite trigger SQL used on Android."""
        import re, sqlite3
        source=(Path(__file__).resolve().parents[1]/"mobile/Services/SalesNetwork.cs").read_text()
        cmds=re.findall(r'await db.ExecuteAsync\(\$?"""\s*(CREATE .*?)\s*"""\)',source,re.S)
        self.assertEqual(len(cmds),5)
        with tempfile.TemporaryDirectory() as td:
            path=Path(td)/"phone.sqlite"; db=sqlite3.connect(path)
            db.execute("CREATE TABLE SalesInvoices(Id INTEGER PRIMARY KEY,InvoiceNumber TEXT,Status INTEGER,Paid INTEGER)")
            for ddl in cmds[:4]: db.execute(ddl)
            for verb in ("INSERT","UPDATE"): db.execute(cmds[4].replace("{when}",verb))
            db.execute("INSERT INTO SalesInvoices VALUES (1,'historic',1,0)")
            self.assertEqual(db.execute("SELECT count(*) FROM SalesSyncOutbox").fetchone(),(0,))
            db.execute("INSERT INTO SalesSyncDestination VALUES(1,'private-server-a')");db.commit()
            with self.assertRaises(RuntimeError):
                with db:
                    db.execute("INSERT INTO SalesInvoices VALUES(2,'fresh',1,60000)")
                    raise RuntimeError("transaction failed")
            self.assertEqual(db.execute("SELECT count(*) FROM SalesSyncOutbox").fetchone(),(0,))
            with db: db.execute("INSERT INTO SalesInvoices VALUES(2,'fresh',1,60000)")
            first=db.execute("SELECT Marker FROM SalesSyncOutbox").fetchone()[0]
            with db:
                db.execute("INSERT INTO SalesSyncFlight VALUES(?,?,?,?)",("private-server-a","fresh",first,'{"paid":60000,"expectedRevision":0}'))
            db.close();db=sqlite3.connect(path)
            self.assertEqual(db.execute("SELECT InvoiceId FROM SalesSyncOutbox").fetchone(),(2,))
            self.assertEqual(db.execute("SELECT Marker,Body FROM SalesSyncFlight").fetchone(),(first,'{"paid":60000,"expectedRevision":0}'))
            with db: db.execute("UPDATE SalesInvoices SET Paid=70000 WHERE Id=2")
            with db: db.execute("UPDATE SalesInvoices SET Status=2 WHERE Id=2")
            target,latest=db.execute("SELECT Destination,Marker FROM SalesSyncOutbox").fetchone()
            self.assertEqual(target,"private-server-a");self.assertNotEqual(first,latest)
            with db: db.execute("DELETE FROM SalesSyncOutbox WHERE Marker=?",(first,))
            self.assertEqual(db.execute("SELECT Marker FROM SalesSyncOutbox").fetchone(),(latest,))
            db.close()

if __name__=="__main__":unittest.main()
