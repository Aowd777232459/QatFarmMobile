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
    attempt = 0
    while time.monotonic() < deadline:
        attempt += 1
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
        if scroll and attempt % 2 == 0:
            # The review table sits below the new financial dashboard cards.
            adb("shell", "input", "swipe", "160", "500", "160", "200", "450")
        time.sleep(2)
    try:
        Path("diagnostics").mkdir(exist_ok=True)
        Path("diagnostics/screen.png").write_bytes(adb("exec-out", "screencap", "-p"))
        Path("diagnostics/window.xml").write_bytes(adb("exec-out", "cat", "/sdcard/farm-window.xml"))
        Path("diagnostics/logcat.txt").write_bytes(adb("logcat", "-d", "-t", "1500"))
    except subprocess.SubprocessError:
        pass
    raise AssertionError(f"Android did not display {label!r}")


if __name__ == "__main__":
    apk = next(Path("verified").glob("*.apk"))
    adb("install", "-r", str(apk))
    adb("shell", "monkey", "-p", "com.qatfarm.mobile.accountingpreview", "1")
    for label in ["دخول", "المزيد", "المحاسبة العامة"]:
        adb("shell", "input", "tap", *find_label(label))
        time.sleep(2)
    find_label("المحاسبة العامة")
    find_label("ميزان المراجعة", scroll=True)
    print("Verified login, navigation, and trial balance on Android.")
