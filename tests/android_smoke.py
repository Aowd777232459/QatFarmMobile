"""Open the installed APK and verify the ledger renders against the Android database."""
from pathlib import Path
import re
import secrets
import sys
import subprocess
import time
import xml.etree.ElementTree as ET


def adb(*args):
    return subprocess.check_output(["adb", *args], timeout=40)


def tree():
    adb("shell", "uiautomator", "dump", "/sdcard/farm-window.xml")
    return ET.fromstring(adb("exec-out", "cat", "/sdcard/farm-window.xml"))


def location(node):
    left, top, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
    return (str((left + right) // 2), str((top + bottom) // 2)) if right > left and bottom > top else None


def find_label(label, scroll=False):
    deadline = time.monotonic() + 110
    while time.monotonic() < deadline:
        try:
            for node in tree().iter("node"):
                if any(label in node.get(key, "") for key in ("text", "content-desc")):
                    if point := location(node): return point
            if scroll:
                w, h = map(int, re.findall(r"(\d+)x(\d+)", adb("shell", "wm", "size").decode())[-1])
                adb("shell", "input", "swipe", str(w//2), str(h*3//4), str(w//2), str(h//3), "350")
        except (ET.ParseError, subprocess.SubprocessError):
            pass
        time.sleep(1)
    raise AssertionError(f"Android did not display {label!r}")


def tap(label, scroll=False):
    adb("shell", "input", "tap", *find_label(label, scroll))


def create_fixture_owner():
    find_label("إنشاء حساب المدير")
    for step, value in enumerate(("QAOwner", "fixture@example.test", secrets.token_hex(12))):
        node = [n for n in tree().iter("node") if n.get("class")=="android.widget.EditText"][step]
        adb("shell", "input", "tap", *location(node))
        adb("shell", "input", "text", value)
        adb("shell", "input", "keyevent", "4")
    tap("إنشاء حساب المدير", scroll=True)


if __name__ == "__main__":
    apk = Path(sys.argv[1]) if len(sys.argv)>1 else next(Path("verified").glob("*.apk"))
    print("Testing",apk,adb("shell","getprop","ro.product.cpu.abilist").decode(),flush=True)
    adb("install", "-r", str(apk))
    adb("shell", "monkey", "-p", "com.qatfarm.mobile", "1")
    create_fixture_owner()
    find_label("لوحة التحكم")
    tap("المزيد")
    tap("المحاسبة العامة", scroll=True)
    find_label("ميزان المراجعة", scroll=True)
    print("Verified login, navigation, and trial balance on Android.")
