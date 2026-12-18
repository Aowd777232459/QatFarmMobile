"""Generate a static awad-updates feed for a verified signed build. Keep its channel key outside Git."""
from argparse import ArgumentParser
from pathlib import Path
import hashlib
import json
import os
import struct
import subprocess
import sys
import zipfile

parser = ArgumentParser(description=__doc__)
parser.add_argument("apk", type=Path)
parser.add_argument("destination", type=Path)
parser.add_argument("--channel-key", type=Path, required=True)
args = parser.parse_args()
# A personalized APK is for direct delivery only. Release updates must never
# contain offline financial records, even when the update channel is encrypted.
with zipfile.ZipFile(args.apk) as archive:
    if any(n.lower().endswith((".awad", ".db3")) for n in archive.namelist()):
        raise SystemExit("Private records detected. Refusing to publish this APK.")
root = Path(__file__).resolve().parents[1]
subprocess.run([sys.executable, root / "tests/verify_release.py", args.apk], check=True)
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from xml.etree import ElementTree
project = ElementTree.parse(root / "mobile/QatFarm.Mobile.csproj")
build = int(project.findtext(".//ApplicationVersion"))
version = project.findtext(".//ApplicationDisplayVersion")
data = args.apk.read_bytes()
key = args.channel_key.read_bytes()
if len(key) != 32 or args.channel_key.resolve().is_relative_to(args.destination.resolve()):
    raise SystemExit("Keep the 32-byte channel key outside the distribution directory.")
cipher = AESGCM(key)
args.destination.mkdir(parents=True, exist_ok=True)
path = args.destination / f"AwadPlus{build}.apk.enc"
step = 1024 * 1024
with path.open("xb") as output:
    for index, start in enumerate(range(0, len(data), step)):
        nonce = os.urandom(12)
        output.write(nonce)
        output.write(cipher.encrypt(nonce, data[start:start + step], struct.pack(">II",build,index)))
manifest = {"build":build, "version":version, "package":project.findtext(".//ApplicationId"),
            "bytes":len(data), "sha256":hashlib.sha256(data).hexdigest(), "format":"gcm-1"}
(args.destination / "latest.json").write_text(json.dumps(manifest, indent=2)+"\n")
