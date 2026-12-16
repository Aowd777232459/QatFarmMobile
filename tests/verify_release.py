"""Verify the release package against Awad Soft's dedicated production certificate."""
import os
from pathlib import Path
import re
import hashlib
import struct
import subprocess
import sys
import zipfile

apk = Path(sys.argv[1])
sdk = Path(os.environ["ANDROID_HOME"]) / "build-tools" / "36.0.0"

def run(tool, *arguments):
    return subprocess.check_output([sdk / tool, *arguments, apk], text=True)

cert = run("apksigner", "verify", "--verbose", "--print-certs")
assert "Signer #1 certificate SHA-256 digest: 173d628ac1f0ee91c906957aec19eaf7245edbe36bcf547bc5a5c04d53cfcaef" in cert
assert "Number of signers: 1" in cert and "Verified using v2 scheme (APK Signature Scheme v2): true" in cert
run("zipalign", "-c", "-P", "16", "4")
info = run("aapt", "dump", "badging")
assert "package: name='com.awadsoft.farms' versionCode='316' versionName='3.1.5'" in info
assert "native-code: 'arm64-v8a'" in info and "application-debuggable" not in info
assert "targetSdkVersion:'36'" in info and "application-label-ar:'عواد سوفت بلس — Awad Soft'" in info
manifest = subprocess.check_output([sdk/"aapt","dump","xmltree",apk,"AndroidManifest.xml"],text=True)
for label in ["REQUEST_INSTALL_PACKAGES", "com.awadsoft.farms.fileProvider", "ZakatReceiver", "BOOT_COMPLETED", "MY_PACKAGE_REPLACED", "POST_NOTIFICATIONS"]:
    assert label in manifest
with zipfile.ZipFile(apk) as package:
    assert not package.testzip()
    paths = set(package.namelist())
    assert not any(s.lower().endswith((".keystore",".jks",".p12",".pfx",".db3")) for s in paths)
    root = "assets/wwwroot/"
    html = package.read(root+"index.html").decode()
    for file in re.findall(r'(?:src|href)="([^"]+)"',html):
        if file != "/":
            assert root+file in paths, file
    assert root+"images/mark.svg" in paths
    assert len([f for f in paths if f.endswith(".ttf")]) >= 6
    native = [p for p in paths if p.endswith(".so")]
    assert "lib/arm64-v8a/libe_sqlite3.so" in native
    for name in native:
        data = package.read(name)
        assert data[:5]==b'\x7fELF\x02' and struct.unpack_from("<H",data,18)[0] == 183
        start, = struct.unpack_from("<Q",data,32)
        stride,count = struct.unpack_from("<HH",data,54)
        offsets = (start+i*stride for i in range(count))
        alignments = [struct.unpack_from("<Q",data,at+48)[0] for at in offsets if struct.unpack_from("<I",data,at)[0]==1]
        assert min(alignments) >= 16384, name
print(f"PASS identity, signing, assets, ZIP and {len(native)} ARM64 ELF files (16 KiB)")
with apk.open("rb") as stream:
    print(hashlib.file_digest(stream,"sha256").hexdigest(), apk.name)
