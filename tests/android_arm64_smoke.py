"""Open the installed APK and verify the ledger renders against the Android database."""
from pathlib import Path
import re
import subprocess
import time
import xml.etree.ElementTree as ET


def adb(*args):
    return subprocess.check_output(["adb", *args], timeout=40)


def find_label(label, scroll=False):
    deadline = time.monotonic() + 110
    labels = set()
    while time.monotonic() < deadline:
        try:
            adb("shell", "uiautomator", "dump", "/sdcard/farm-window.xml")
            tree = ET.fromstring(adb("exec-out", "cat", "/sdcard/farm-window.xml"))
            for node in tree.iter("node"):
                value = node.get("text") or node.get("content-desc") or ""
                if node.get("class") != "android.widget.EditText" and not node.get("password") == "true" and len(value) <= 90 and not "@" in value:
                    labels.add(value)
                if label in value:
                    left, top, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
                    if right > left and bottom > top:
                        print("Found", label, flush=True)
                        return str((left + right) // 2), str((top + bottom) // 2)
        except (ET.ParseError, subprocess.SubprocessError):
            pass
        if scroll:
            size = adb("shell", "wm", "size").decode()
            width, height = map(int, re.findall(r"(\d+)x(\d+)", size)[-1])
            adb("shell", "input", "swipe", str(width//2), str(height*3//4), str(width//2), str(height//3), "450")
        time.sleep(2)
    print("Visible labels on fresh test device:", sorted(labels), flush=True)
    raise AssertionError(f"Android did not display {label!r}")


if __name__ == "__main__":
    apk = next(Path("verified").glob("*.apk"))
    print("Android ABIs:", adb("shell", "getprop", "ro.product.cpu.abilist").decode(), flush=True)
    print(adb("install", "-r", str(apk)).decode(), flush=True)
    adb("shell", "wm", "size", "1080x2400")
    adb("shell", "wm", "density", "320")
    adb("shell", "monkey", "-p", "com.qatfarm.mobile.accountingarm64", "1")
    for label in ["دخول", "المزيد", "المحاسبة العامة"]:
        adb("shell", "input", "tap", *find_label(label))
    time.sleep(3)
    find_label("إيرادات الفترة", scroll=True)
    find_label("ميزان المراجعة", scroll=True)
    print("Verified login, navigation, and trial balance on Android.")
