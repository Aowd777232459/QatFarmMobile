#!/usr/bin/env bash
# Loopback TLS server and real C#/SQLite client; no live data or network service.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'if [[ -n ${pid:-} ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi; rm -rf "$tmp"' EXIT
export AWAD_TLS_TEST="$tmp"
export PYTHONPATH="$root/sync"
export PYTHONDONTWRITEBYTECODE=1
python3 - "$root/QatFarmMobile_Source_1.2.1_FIXED.zip" "$tmp/DomainModels.cs" <<'PY'
import sys,zipfile
from pathlib import Path
with zipfile.ZipFile(sys.argv[1]) as z:
    matches=[name for name in z.namelist() if name.endswith('/QatFarm.Mobile/Models/DomainModels.cs')]
    assert len(matches)==1
    Path(sys.argv[2]).write_bytes(z.read(matches[0]))
PY
cp "$root/sync/qa/Program.cs" "$root/mobile/Services/SalesNetwork.cs" "$tmp/"
cat > "$tmp/check.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="sqlite-net-pcl" Version="1.11.285"/></ItemGroup>
</Project>
XML
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost -addext subjectAltName=DNS:localhost \
  -keyout "$tmp/key.pem" -out "$tmp/cert.pem" >/dev/null 2>&1
python3 - <<'PY' &
from server import init,handler
from pathlib import Path
import os,ssl,http.server,socket
p=Path(os.environ["AWAD_TLS_TEST"])
db=p/"sales.db";init(str(db))
Base=handler(str(db),"r"*40,"a"*40)
class BrokenAck(Base):
    def reply(self,code,data):
        if self.command=="PUT" and code==200 and (p/"drop").exists():
            (p/"drop").unlink()
            self.close_connection=True
            self.connection.shutdown(socket.SHUT_RDWR)
            self.connection.close()
            return
        super().reply(code,data)
srv=http.server.ThreadingHTTPServer(("127.0.0.1",0),BrokenAck)
ctx=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER);ctx.load_cert_chain(p/"cert.pem",p/"key.pem")
srv.socket=ctx.wrap_socket(srv.socket,server_side=True)
(p/"port").write_text(str(srv.server_port))
srv.serve_forever()
PY
pid=$!
for _ in {1..30}; do [[ -s "$tmp/port" ]] && break; sleep 0.15; done
export AWAD_TLS_PORT="$(cat "$tmp/port")"
export SSL_CERT_FILE="$tmp/cert.pem"
"${DOTNET_EXE:-dotnet}" run --project "$tmp/check.csproj" -p:NuGetAudit=false --no-launch-profile
