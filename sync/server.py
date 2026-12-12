"""Authenticated TLS sales register for QatFarm. Single writer per invoice."""
import argparse
import hmac
import hashlib
from datetime import date
import json
import os
import re
import sqlite3
import ssl
from decimal import Decimal, InvalidOperation
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

MAX_BODY=65536
MONEY=("gross","expenses","zakat","net","paid","due")
def connect(path):
    db=sqlite3.connect(path,timeout=10)
    db.execute("PRAGMA busy_timeout=10000")
    return db

def init(path):
    with connect(path) as db:
        db.execute("PRAGMA journal_mode=WAL")
        db.execute("""CREATE TABLE IF NOT EXISTS sales(
          number TEXT PRIMARY KEY, origin TEXT NOT NULL, payload TEXT NOT NULL,
          revision INTEGER NOT NULL DEFAULT 1, updated TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
          device_hash TEXT)""")
        if "device_hash" not in {row[1] for row in db.execute("PRAGMA table_info(sales)")}:
            db.execute("ALTER TABLE sales ADD COLUMN device_hash TEXT")

def validate(d):
    if not isinstance(d,dict): raise ValueError("invalid payload")
    for key,maxlen in (("number",100),("origin",64),("farm",200),("date",32),("status",32)):
        if not isinstance(d.get(key),str) or not 0<len(d[key])<=maxlen: raise ValueError(key)
    if not re.fullmatch(r"[A-Za-z0-9_-]+",d["number"]) or not re.fullmatch(r"[a-fA-F0-9]{32}",d["origin"]):
        raise ValueError("identifier")
    if d["status"] not in ("Posted","Cancelled","Draft"): raise ValueError("status")
    if date.fromisoformat(d["date"]).isoformat()!=d["date"]: raise ValueError("date")
    v={}
    for key in MONEY:
        try: n=Decimal(str(d[key]))
        except (KeyError,InvalidOperation): raise ValueError(key)
        if not n.is_finite() or abs(n)>Decimal("1000000000000000") or n!=n.quantize(Decimal(".01")):
            raise ValueError(key)
        if key!="net" and n<0: raise ValueError(key)
        v[key]=n.quantize(Decimal(".01"))
    if v["net"]!=v["gross"]-v["expenses"]-v["zakat"] or v["due"]!=max(0,v["gross"]-v["paid"]) or v["paid"]>v["gross"]:
        raise ValueError("unbalanced invoice")
    return {k:d[k] for k in ("number","origin","farm","date","status")} | {k:str(v[k]) for k in MONEY}

def store(path,d,*,device=None,expected=None):
    # A legacy writer cannot change a row after its owner promotes it to v2.
    secure=device is not None
    if secure:
        if not isinstance(device,str) or not re.fullmatch(r"[a-f0-9]{64}",device):
            raise ValueError("device credential")
        if type(expected) is not int or not 0<=expected<2**63-1:
            raise ValueError("expected revision")
    d=validate(d)
    raw=json.dumps(d,ensure_ascii=False,sort_keys=True)
    salt=device and hashlib.sha256(device.encode("ascii")).hexdigest()
    with connect(path) as db:
        db.execute("BEGIN IMMEDIATE")
        old=db.execute("SELECT origin,payload,revision,device_hash FROM sales WHERE number=?",(d["number"],)).fetchone()
        if old:
            origin,oldraw,rev,oldhash=old
            if origin!=d["origin"] or (oldhash and (not salt or not hmac.compare_digest(oldhash,salt))):
                return 409,{"error":"invoice owned by another device"}
            # Normalize 1.7.2 payloads written before money strings were fixed
            # to two places, without treating normalization as a sale change.
            same=validate(json.loads(oldraw))==d
            if same:
                if secure and not oldhash:
                    db.execute("UPDATE sales SET device_hash=? WHERE number=?",(salt,d["number"]))
                return 200,{"revision":rev}
            if secure and (not oldhash or rev!=expected):
                return 409,{"error":"revision conflict"}
        elif secure and expected!=0:
            return 409,{"error":"revision conflict"}
        rev=old[2]+1 if old else 1
        db.execute("""INSERT INTO sales(number,origin,payload,revision,device_hash) VALUES(?,?,?,?,?)
          ON CONFLICT(number) DO UPDATE SET payload=excluded.payload,revision=excluded.revision,
          device_hash=excluded.device_hash,updated=CURRENT_TIMESTAMP""",
          (d["number"],d["origin"],raw,rev,salt))
        return 200,{"revision":rev}

def listing(path,*,version=1):
    with connect(path) as db:
        rows=db.execute("SELECT payload,revision FROM sales ORDER BY updated DESC,number LIMIT 10000").fetchall()
    result=[json.loads(p)|{"revision":r} for p,r in rows]
    if version>=2:
        for row in result: row.pop("origin",None)
    return result

def handler(path,read_token,write_token):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self,*args): pass # never log financial payloads or auth headers
        def reply(self,code,data):
            raw=json.dumps(data,ensure_ascii=False).encode()
            self.send_response(code)
            self.send_header("Content-Type","application/json; charset=utf-8")
            self.send_header("Cache-Control","no-store")
            self.send_header("Content-Length",str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)
        def authorized(self,write=False):
            auth=self.headers.get("Authorization","").encode("utf-8")
            return hmac.compare_digest(auth,("Bearer "+write_token).encode("utf-8")) or (not write and hmac.compare_digest(auth,("Bearer "+read_token).encode("utf-8")))
        def do_GET(self):
            if self.path not in ("/v1/sales","/v2/sales"): return self.reply(404,{"error":"not found"})
            if not self.authorized(): return self.reply(401,{"error":"unauthorized"})
            self.reply(200,listing(path,version=2))
        def do_PUT(self):
            if self.path!="/v2/sales": return self.reply(404,{"error":"upgrade the publisher to protocol v2"})
            if not self.authorized(True): return self.reply(401,{"error":"unauthorized"})
            try:
                size=int(self.headers.get("Content-Length","0"))
                if not 0<size<=MAX_BODY: return self.reply(413,{"error":"size"})
                data=json.loads(self.rfile.read(size))
                code,body=store(path,data,device=self.headers.get("X-Awad-Device",""),expected=data.get("expectedRevision"))
            except (ValueError,TypeError,KeyError,ArithmeticError): return self.reply(400,{"error":"invalid invoice"})
            self.reply(code,body)
    return Handler

def main():
    p=argparse.ArgumentParser()
    p.add_argument("--db",required=True);p.add_argument("--cert",required=True);p.add_argument("--key",required=True)
    p.add_argument("--host",default="127.0.0.1");p.add_argument("--port",type=int,default=8443)
    a=p.parse_args()
    read=os.environ.get("QATFARM_READ_TOKEN","");write=os.environ.get("QATFARM_WRITE_TOKEN","")
    if min(len(read),len(write))<32 or read==write: raise SystemExit("Set distinct read/write tokens, at least 32 characters")
    os.umask(0o077)
    init(a.db)
    server=ThreadingHTTPServer((a.host,a.port),handler(a.db,read,write))
    ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER);ctx.minimum_version=ssl.TLSVersion.TLSv1_2
    ctx.load_cert_chain(a.cert,a.key)
    server.socket=ctx.wrap_socket(server.socket,server_side=True)
    server.serve_forever()
if __name__=="__main__":main()
