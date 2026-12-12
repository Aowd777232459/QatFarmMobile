"""Open the installed APK and verify the ledger renders against the Android database."""
from pathlib import Path
import re
import secrets
import subprocess
import time
import xml.etree.ElementTree as ET


def adb(*args):
    return subprocess.check_output(["adb", *args], timeout=40)


def find_label(label):
    deadline = time.monotonic() + 110
    while time.monotonic() < deadline:
        try:
            adb("shell", "uiautomator", "dump", "/sdcard/farm-window.xml")
            tree = ET.fromstring(adb("exec-out", "cat", "/sdcard/farm-window.xml"))
            for node in tree.iter("node"):
                if any(label in node.get(key, "") for key in ("text", "content-desc")):
                    left, top, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
                    if right > left and bottom > top:
                        return str((left + right) // 2), str((top + bottom) // 2)
        except (ET.ParseError, subprocess.SubprocessError):
            pass
        time.sleep(2)
    raise AssertionError(f"Android did not display {label!r}")


if __name__ == "__main__":
    apk = next(Path("verified").glob("*.apk"))
    adb("install", "-r", str(apk))
    adb("shell", "monkey", "-p", "com.qatfarm.mobile", "1")
    find_label("إنشاء حساب المدير")
    for i, value in enumerate(("FarmOwner", "owner@awad.test", secrets.token_hex(10))):
        adb("shell", "uiautomator", "dump", "/sdcard/farm-window.xml")
        tree = ET.fromstring(adb("exec-out", "cat", "/sdcard/farm-window.xml"))
        fields = [node for node in tree.iter("node") if node.get("class") == "android.widget.EditText"]
        x1, y1, x2, y2 = map(int, re.findall(r"\d+", fields[i].get("bounds")))
        adb("shell", "input", "tap", str((x1+x2)//2), str((y1+y2)//2))
        adb("shell", "input", "text", value)
        time.sleep(1)
    adb("shell", "input", "keyevent", "KEYCODE_ENTER")
    for label in ["المزيد", "المحاسبة العامة"]:
        adb("shell", "input", "tap", *find_label(label))
    find_label("إيرادات الفترة")
    for _ in range(4):
        adb("shell", "uiautomator", "dump", "/sdcard/farm-window.xml")
        if "ميزان المراجعة" in adb("exec-out", "cat", "/sdcard/farm-window.xml").decode():
            break
        adb("shell", "input", "swipe", "400", "1350", "400", "490", "500")
    find_label("ميزان المراجعة")
    print("Verified login, navigation, and trial balance on Android.")
