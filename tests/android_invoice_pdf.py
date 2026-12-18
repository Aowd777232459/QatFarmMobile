"""Exercise a real two-item invoice and Arabic PDFs through the Android UI.

Run on a fresh, root-capable google_apis emulator (never a physical phone):
    python3 tests/android_invoice_pdf.py verified/tests.apk --reset --output verified/android

Host prerequisites: adb and poppler-utils (pdfinfo, pdftotext, pdffonts,
pdftoppm). The existing android_smoke.py remains a separate minimal smoke test.
No debug WebView, database injection or production-only test hooks are used.
"""
from argparse import ArgumentParser
from collections import defaultdict
from decimal import Decimal
from pathlib import Path
import json
import re
import shutil
import sqlite3
import subprocess
import time
import unicodedata
import xml.etree.ElementTree as ET

import android_smoke as smoke

APP = "com.awadsoft.farms"
FARM = "QA_FARM_CI"
CUSTOMER = "QA_CUSTOMER_CI"
REFERENCE = "QA_PDF_REFERENCE_" + "LONG0123456789_" * 18 + "END"
MIXED_REFERENCE = "QA_RTL_REFERENCE_" + "MIXED0123456789_" * 18 + "END"
adb = smoke.adb


def progress(message):
    print(message, flush=True)


def live_tree():
    # A failed accessibility dump must never reuse an earlier screen snapshot.
    failure = None
    for _ in range(3):
        try:
            adb("shell", "rm", "-f", "/sdcard/farm-window.xml")
            adb("shell", "uiautomator", "dump", "/sdcard/farm-window.xml")
            return ET.fromstring(adb("exec-out", "cat", "/sdcard/farm-window.xml"))
        except (ET.ParseError, subprocess.SubprocessError) as exc:
            failure = exc
            time.sleep(.5)
    raise AssertionError("Could not read the current Android accessibility tree") from failure


def normalize(value):
    return " ".join(unicodedata.normalize("NFKC", value).split())


def matches(node, label, exact=True):
    wanted = normalize(label)
    return any((normalize(node.get(key, "")) == wanted if exact else wanted in normalize(node.get(key, "")))
               for key in ("text", "content-desc", "hint"))


def bounds(node):
    values = re.findall(r"\d+", node.get("bounds", ""))
    return tuple(map(int, values)) if len(values) == 4 else (0, 0, 0, 0)


def scoped_nodes(nodes, section=None):
    if section is None:
        return list(enumerate(nodes))
    start = next((i for i, node in enumerate(nodes) if matches(node, section)), None)
    if start is None:
        return []
    end = next((i for i in range(start + 1, len(nodes))
                if (nodes[i].get("text", "").startswith("الصنف رقم ") and not matches(nodes[i], section))
                or matches(nodes[i], "إضافة نوعية قات أخرى", False)), len(nodes))
    return list(enumerate(nodes))[start:end]


class Ui:
    def __init__(self, output):
        self.output = output
        self.width, self.height = map(int, re.findall(r"(\d+)x(\d+)", adb("shell", "wm", "size").decode())[-1])

    def swipe(self, direction="down", distance=.40):
        top, bottom = int(self.height * .25), int(self.height * .72)
        if direction == "down":
            start, end = bottom, max(top, bottom - int(self.height * distance))
        else:
            start, end = top, min(bottom, top + int(self.height * distance))
        adb("shell", "input", "swipe", str(self.width // 2), str(start), str(self.width // 2), str(end), "350")

    def visible(self, node, form=False):
        left, top, right, bottom = bounds(node)
        if right <= left or bottom <= top or node.get("enabled") == "false":
            return False
        y = (top + bottom) / 2
        return 0 < y < self.height and (not form or self.height * .16 < y < self.height * .82)

    def content_indexes(self, nodes):
        controls = {"android.widget.EditText", "android.widget.Spinner", "android.widget.Button", "android.widget.CheckBox"}
        return [i for i, node in enumerate(nodes) if self.visible(node, form=True)
                and node.get("class") != "android.webkit.WebView"
                and (len(node) == 0 or node.get("class") in controls)
                and (node.get("text") or node.get("content-desc") or node.get("class") in controls)]

    def direction_for(self, nodes, target_indexes, fallback="down"):
        visible_indexes = self.content_indexes(nodes)
        if target_indexes and visible_indexes:
            if min(target_indexes) > max(visible_indexes):
                return "down"
            if max(target_indexes) < min(visible_indexes):
                return "up"
        return fallback

    def find(self, label, exact=True, direction="down", timeout=75, clickable=False, section=None):
        deadline = time.monotonic() + timeout
        previous = None
        unchanged = 0
        current_direction = direction
        while time.monotonic() < deadline:
            root = live_tree()
            nodes = list(root.iter("node"))
            scoped = scoped_nodes(nodes, section)
            navigation = label in ("الرئيسية", "التربية", "فاتورة", "العملاء", "المزيد")
            targets = [(i, n) for i, n in scoped if matches(n, label, exact) and (not clickable or n.get("clickable") == "true")]
            candidates = [n for _, n in targets if self.visible(n, form=not navigation)]
            if candidates:
                return min(candidates, key=lambda n: (n.get("clickable") != "true", bounds(n)[3] - bounds(n)[1]))
            current_direction = self.direction_for(nodes, [i for i, _ in targets], current_direction)
            signature = tuple((n.get("text"), n.get("bounds")) for n in nodes if self.visible(n))
            unchanged = unchanged + 1 if signature == previous else 0
            previous = signature
            if unchanged >= 2:
                current_direction = "up" if current_direction == "down" else "down"
                unchanged = 0
            for message in ("تعذر فتح الصفحة", "تعذر تجهيز الفاتورة", "تعذر تجهيز التقرير", "تعذر تحميل بيانات الفاتورة"):
                if any(matches(n, message, False) and self.visible(n) for n in root.iter("node")):
                    raise AssertionError(message)
            self.swipe(current_direction)
        raise AssertionError(f"Android UI did not show {label!r}")

    def tap(self, label, exact=True, direction="down"):
        progress(f"[UI] Tap {label}")
        adb("shell", "input", "tap", *smoke.location(self.find(label, exact, direction)))

    def section(self, title):
        # Bring the section title towards the top, so its controls are not under
        # the fixed bottom navigation. Every coordinate comes from the live tree.
        node = self.find(title)
        if bounds(node)[1] > self.height * .40:
            self.swipe("down", min(.40, bounds(node)[1] / self.height - .22))

    def field(self, label, value, section=None):
        progress(f"[UI] Fill {label}" + (f" ({section})" if section else ""))
        if not re.fullmatch(r"[A-Za-z0-9@._-]+", value):
            raise ValueError("This UI fixture intentionally types ASCII without shell metacharacters.")
        if section:
            self.section(section)
        deadline = time.monotonic() + 75
        current_direction = "down"
        while time.monotonic() < deadline:
            root = live_tree()
            nodes = list(root.iter("node"))
            scoped = scoped_nodes(nodes, section)
            labels = [(i, n) for i, n in scoped if matches(n, label) or
                      (n.get("class") == "android.widget.EditText" and matches(n, label, False))]
            target_indexes = []
            for index, node in labels:
                candidates = ([node] if node.get("class") == "android.widget.EditText" else [])
                candidates += [n for n in node.iter("node") if n is not node and n.get("class") == "android.widget.EditText"]
                following = next((n for i, n in scoped if i > index and n.get("class") == "android.widget.EditText"), None)
                if following is not None:
                    candidates.append(following)
                if candidates:
                    target_indexes.append(index)
                if not self.visible(node, form=True):
                    continue
                control = next((n for n in candidates if self.visible(n, form=True)), None)
                if control is None:
                    continue
                adb("shell", "input", "tap", *smoke.location(control))
                focused = [n for n in live_tree().iter("node")
                           if n.get("class") == "android.widget.EditText" and n.get("focused") == "true"]
                if len(focused) != 1:
                    raise AssertionError(f"No unique focused field after selecting {label!r}")
                # Delete the existing field text using normal keyboard events.
                # This does not depend on a clipboard helper or a special IME.
                old = focused[0].get("text", "")
                adb("shell", "input", "keyevent", "KEYCODE_MOVE_END")
                adb("shell", "input", "keyevent", *(["KEYCODE_DEL"] * max(1, len(old) + 1)))
                adb("shell", "input", "text", value)
                adb("shell", "input", "keyevent", "KEYCODE_BACK")
                return
            current_direction = self.direction_for(nodes, target_indexes, current_direction)
            self.swipe(current_direction, .25)
        raise AssertionError(f"No editable Android field for {label!r}")

    def select(self, label, option, section=None):
        progress(f"[UI] Select {label}: {option}" + (f" ({section})" if section else ""))
        if section:
            self.section(section)
        # Chromium exposes a select as a clickable View named by its label,
        # not by its displayed current option (observed on the API 35 runner).
        node = self.find(label, clickable=True, section=section)
        adb("shell", "input", "tap", *smoke.location(node))
        self.tap(option)

    def capture(self, name):
        self.output.mkdir(parents=True, exist_ok=True)
        for suffix, command in (("xml", ("exec-out", "cat", "/sdcard/farm-window.xml")),
                                ("png", ("exec-out", "screencap", "-p")),
                                ("logcat.txt", ("logcat", "-d", "-t", "600"))):
            try:
                (self.output / f"{name}.{suffix}").write_bytes(adb(*command))
            except subprocess.SubprocessError:
                pass


def require_emulator_root():
    if adb("shell", "getprop", "ro.kernel.qemu").strip() != b"1":
        raise RuntimeError("This fixture is restricted to an Android emulator; it will not modify a physical phone.")
    adb("root")
    adb("wait-for-device")
    if adb("shell", "id", "-u").strip() != b"0":
        raise RuntimeError("Full PDF verification requires a root-capable google_apis emulator. Use android_smoke.py for the separate basic check.")


def fixture(ui):
    progress("[UI] Create the synthetic fixture owner")
    smoke.create_fixture_owner()
    ui.find("لوحة التحكم")
    ui.tap("المزيد")
    ui.tap("المزارع")
    ui.field("اسم المزرعة", FARM)
    ui.field("اسم المالك", "QA_OWNER_CI")
    ui.tap("مع شريك")
    ui.field("نسبة الشريك من صافي البيع ٪", "30")
    ui.find("الشريك 30", exact=False)
    ui.capture("ownership")
    ui.tap("حفظ")
    ui.find("تم الحفظ.")
    ui.tap("العملاء")
    ui.field("الاسم", CUSTOMER)
    ui.field("حد الائتمان", "2000")
    ui.tap("حفظ")
    ui.find("تم الحفظ.")
    ui.tap("المزيد")
    ui.tap("المزارع")
    ui.tap("فاتورة جديدة")
    ui.find("فاتورة بيع جديدة")
    ui.select("حساب العميل", CUSTOMER)
    ui.select("الصنف", "أميال رقم واحد", "الصنف رقم 1")
    ui.field("عدد الحبات", "2", "الصنف رقم 1")
    ui.field("سعر الحبة (ريال)", "200", "الصنف رقم 1")
    ui.tap("إضافة نوعية قات أخرى", exact=False)
    ui.select("الصنف", "أميال مخضر", "الصنف رقم 2")
    ui.field("عدد الحبات", "3", "الصنف رقم 2")
    ui.field("سعر الحبة (ريال)", "75", "الصنف رقم 2")
    ui.tap("＋ السقي")
    ui.field("المبلغ (ريال يمني)", "25")
    ui.field("البيان", MIXED_REFERENCE)
    ui.tap("بعد خصم المصروفات")
    ui.field("نسبة الزكاة %", "5")
    ui.field("المبلغ المدفوع", "200")
    ui.field("ملاحظات الفاتورة", REFERENCE)
    # Check the editor itself before persisting. Keep the fast Android input
    # events above intact so a lost digit cannot pass by retrying a field.
    ui.find("625.00", exact=False)
    ui.find("425.00", exact=False)
    ui.find("399.00", exact=False)
    ui.find("171.00", exact=False)
    ui.capture("invoice-totals")
    progress("[UI] Editor gross and unpaid totals matched before saving")
    ui.tap("حفظ واعتماد الفاتورة")
    ui.find("عدد الفواتير المعتمدة")
    ui.capture("saved-invoice")
    progress("[UI] Multi-item invoice saved and register displayed")


def pdf_files():
    output = adb("shell", "find", f"/data/user/0/{APP}/cache", "-type", "f", "-name", "*.pdf").decode()
    return {line.strip() for line in output.splitlines() if line.strip().endswith(".pdf")}


def export_pdf(ui, label, prefix):
    progress(f"[PDF] Generate {prefix} through the app share action")
    before = pdf_files()
    ui.tap(label, direction="up" if prefix == "Invoices-" else "down")
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        resumed = adb("shell", "dumpsys", "activity", "activities").decode(errors="replace")
        chooser = any(("ChooserActivity" in line or "intentresolver" in line) and "ResumedActivity" in line
                      for line in resumed.splitlines())
        created = [name for name in pdf_files() - before if Path(name).name.startswith(prefix)]
        if chooser and created:
            if len({Path(name).name for name in created}) != 1:
                raise AssertionError(f"Expected one new {prefix} PDF, got {created}")
            created.sort(key=len)  # A FileProvider may create a sharing copy.
            target = ui.output / "pdfs" / Path(created[0]).name
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(adb("exec-out", "cat", created[0]))
            progress(f"[PDF] Share sheet opened; copied {target.name}")
            adb("shell", "input", "keyevent", "KEYCODE_BACK")
            return target
        root = live_tree()
        if any(matches(n, "تعذر تجهيز", False) and ui.visible(n) for n in root.iter("node")):
            raise AssertionError("Android reported that the PDF could not be generated")
        time.sleep(1)
    raise AssertionError("PDF generation did not produce a new document and open the Android share sheet")


def geometric_pdf_lines(path):
    # Poppler's plain-text bidi inference can move a trailing underscore even
    # when it is visibly at the right edge of an LTR reference. Bbox words retain
    # its actual position. Read ASCII references by x within each physical row.
    raw = subprocess.check_output(["pdftotext", "-bbox-layout", str(path), "-"], text=True)
    path.with_suffix(".bbox.xml").write_text(raw)
    result = []
    for page in ET.fromstring(raw).findall(".//{*}page"):
        rows = []
        words = sorted(page.findall(".//{*}word"), key=lambda w: (float(w.get("yMin")), float(w.get("xMin"))))
        for word in words:
            top, bottom = float(word.get("yMin")), float(word.get("yMax"))
            if top < 80:  # Repeated report header only; body starts at y=90.
                continue
            # Different embedded fonts can have different vertical bounds on
            # the same baseline. Merge only boxes with substantial overlap.
            row = next((r for r in rows if min(bottom, r["bottom"]) - max(top, r["top"])
                        >= .5 * min(bottom - top, r["bottom"] - r["top"])), None)
            if row is None:
                row = {"top": top, "bottom": bottom, "words": []}
                rows.append(row)
            row["top"], row["bottom"] = min(top, row["top"]), max(bottom, row["bottom"])
            row["words"].append(word)
        result.extend(sorted(row["words"], key=lambda w: float(w.get("xMin")))
                      for row in sorted(rows, key=lambda r: r["top"]))
    return result


def compact_pdf_words(words):
    text = "".join("".join(word.itertext()) for word in words)
    return "".join(c for c in unicodedata.normalize("NFKC", text)
                   if not c.isspace() and unicodedata.category(c) != "Cf")


def verify_pdf(path, min_pages):
    progress(f"[PDF] Verify Arabic content, totals, pagination and fonts: {path.name}")
    metadata = subprocess.check_output(["pdfinfo", str(path)], text=True)
    pages = int(re.search(r"^Pages:\s+(\d+)$", metadata, re.M).group(1))
    assert pages >= min_pages, f"Expected a paginated report, got {pages} pages"
    extracted = subprocess.check_output(["pdftotext", "-layout", str(path), "-"], text=True)
    normalized = unicodedata.normalize("NFKC", extracted)
    compact = "".join(c for c in normalized
                      if not c.isspace() and unicodedata.category(c) != "Cf")
    path.with_suffix(".txt").write_text(extracted)
    for token in (FARM, CUSTOMER, "625.00", "25.00", "30.00", "570.00", "200.00", "425.00"):
        assert token in compact, f"Missing or truncated invoice content in {path.name}: {token}"
    # These A4 documents reserve y=0..78 for their repeated title, farm and page
    # number. The reference must match every character in its visible LTR order,
    # including continuations on another page, without a repeated header.
    assert re.search(r"^Page size:\s+595\s+x\s+842\s+pts", metadata, re.M), "Unexpected PDF page dimensions"
    body = subprocess.check_output(["pdftotext", "-layout", "-r", "72", "-x", "0", "-y", "80", "-W", "595", "-H", "762", str(path), "-"], text=True)
    path.with_suffix(".body.txt").write_text(body)
    geometric_lines = geometric_pdf_lines(path)
    body_compact = compact_pdf_words(word for line in geometric_lines for word in line)
    reference = re.search(r"QA_PDF_REFERENCE_.*?END", body_compact)
    assert reference and reference.group() == REFERENCE, f"Missing, reordered or truncated reference in {path.name}: {reference.group() if reference else 'not found'}"
    reference_start = next(i for i, line in enumerate(geometric_lines) if "QA_PDF_REFERENCE_" in compact_pdf_words(line))
    reference_block = ""
    for line in geometric_lines[reference_start:]:
        text = compact_pdf_words(line)
        if re.search(r"[\u0621-\u064a]", text):
            break
        reference_block += "".join(re.findall(r"[A-Za-z0-9_]", text))
    assert reference_block == REFERENCE, "The invoice reference contains a duplicated or clipped continuation line"
    # The same expense description is printed in a narrow table column and in
    # the Arabic-prefixed paragraph "البيان: ...". Verify these independently:
    # other table columns legitimately interrupt whole-page extraction order.
    # Bbox Arabic words use visual glyph order; only the known label is located
    # in either orientation. Reference characters themselves are never reversed.
    description_start = next((i for i, line in enumerate(geometric_lines)
                              if any(label in compact_pdf_words(line) for label in ("البيان", "البيان"[::-1]))), None)
    assert description_start is not None, "The Arabic-prefixed expense description is missing"
    description = ""
    for index, line in enumerate(geometric_lines[description_start:]):
        # This paragraph has one Arabic label and the known ASCII reference.
        # Keep every reference character in the extracted order, including its
        # first line, which can visually precede the RTL label on the same row.
        text = compact_pdf_words(line)
        if index > 0 and re.search(r"[\u0621-\u064a]", text):
            break
        description += "".join(re.findall(r"[A-Za-z0-9_]", text))
    assert description == MIXED_REFERENCE, f"Mixed Arabic/Latin paragraph lost bidi context in {path.name}: {description}"
    expense_column = "\n".join(compact_pdf_words(word for word in line
                               if float(word.get("xMin")) >= 169 and float(word.get("xMax")) <= 284)
                               for line in geometric_lines)
    path.with_suffix(".expense-column.txt").write_text(expense_column)
    column_compact = "".join(expense_column.split())
    table_reference = re.search(r"QA_RTL_REFERENCE_.*?END", column_compact)
    assert table_reference and table_reference.group() == MIXED_REFERENCE, f"Expense table reference is incomplete or reordered in {path.name}"
    arabic_characters = len(re.findall(r"[\u0621-\u064a]", normalized))
    assert arabic_characters >= 150, "Arabic text is absent or not extractable"
    fonts = subprocess.check_output(["pdffonts", str(path)], text=True)
    font_rows = [row.split() for row in fonts.splitlines()[2:] if row.strip()]
    assert font_rows and all(len(row) >= 6 and row[-5] == "yes" for row in font_rows), "PDF fonts are not embedded"
    assert "Noto" in fonts, "Expected the bundled Arabic font in the generated PDF"
    path.with_suffix(".fonts.txt").write_text(fonts)
    subprocess.run(["pdftoppm", "-r", "100", "-png", str(path), str(path.with_suffix(""))], check=True)
    return {"file": path.name, "pages": pages, "embedded_fonts": len(font_rows), "arabic_characters": arabic_characters, "reference_characters": len(reference.group()), "mixed_reference_characters": len(description), "table_reference_characters": len(table_reference.group())}


def verify_database(output):
    progress("[DATA] Stop the emulator app and copy its committed fixture database")
    adb("shell", "am", "force-stop", APP)
    directory = output / "database"
    directory.mkdir(parents=True, exist_ok=True)
    target = directory / "QatFarmMobile.db3"
    for suffix in ("", "-wal", "-shm"):
        source = f"/data/user/0/{APP}/files/QatFarmMobile.db3{suffix}"
        exists = subprocess.run(["adb", "shell", "test", "-f", source], check=False, capture_output=True, timeout=40).returncode == 0
        if not exists:
            if not suffix:
                raise AssertionError("The Android app did not create its expected database")
            continue
        Path(str(target) + suffix).write_bytes(adb("exec-out", "cat", source))
    with sqlite3.connect(f"file:{target}?mode=ro", uri=True) as db:
        db.row_factory = sqlite3.Row
        assert db.execute("PRAGMA integrity_check").fetchone()[0] == "ok"
        invoice = db.execute("SELECT i.* FROM SalesInvoices i JOIN Farms f ON f.Id=i.FarmId WHERE f.Name=? AND i.IsDeleted=0", (FARM,)).fetchall()
        assert len(invoice) == 1, "Expected one committed invoice, with no duplicate save"
        invoice = invoice[0]
        assert invoice["Notes"] == REFERENCE, "The Android input did not persist the complete reference before PDF generation"
        for column, expected in {"GrossAmount": "625", "TotalExpenses": "25", "ZakatAmount": "30", "NetAmount": "570", "AmountPaid": "200", "AmountDue": "425"}.items():
            assert Decimal(str(invoice[column])) == Decimal(expected), (column, invoice[column], expected)
        assert invoice["Status"] == 1 and invoice["ZakatAfterExpenses"] == 1 and invoice["PaymentMethod"] == 0
        items = db.execute("SELECT Quantity,UnitPrice,TotalPrice,QatTypeId FROM SalesInvoiceItems WHERE InvoiceId=? AND IsDeleted=0 ORDER BY Id", (invoice["Id"],)).fetchall()
        assert [(r[0], Decimal(str(r[1])), Decimal(str(r[2]))) for r in items] == [(2, Decimal(200), Decimal(400)), (3, Decimal(75), Decimal(225))]
        assert len({r[3] for r in items}) == 2
        expenses = db.execute("SELECT Amount,Notes FROM InvoiceExpenses WHERE InvoiceId=? AND IsDeleted=0", (invoice["Id"],)).fetchall()
        assert len(expenses) == 1 and Decimal(str(expenses[0]["Amount"])) == 25
        assert expenses[0]["Notes"] == MIXED_REFERENCE, "The Android input did not persist the complete expense reference"
        policy, = db.execute("SELECT * FROM FarmSettlementPolicies WHERE FarmId=?", (invoice["FarmId"],))
        assert (policy["OwnerPercent"], policy["ShareOfPartnerPercent"]) == (70, 0)
        progress("[OWNERSHIP] 30% direct partner share saved with farm, no additional split")
        journal = (Path(__file__).resolve().parents[1] / "mobile/Services/Ledger.cs").read_text().split('"""')[1]
        balances = defaultdict(int)
        for _, _, debit, credit, cents in db.execute(journal, (2**63 - 1,)):
            assert cents > 0 and debit != credit
            balances[debit] += cents
            balances[credit] -= cents
        assert dict(balances) == {"110": 42500, "401": -62500, "101": 17500, "501": 2500, "503": 3000, "202": -3000}, dict(balances)
        assert sum(balances.values()) == 0
        progress("[DATA] Complete invoice reference, two lines, totals and six ledger balances matched")
        return {"invoice_id": invoice["Id"], "invoice_number": invoice["InvoiceNumber"], "items": len(items), "reference_characters": len(invoice["Notes"]), "expense_reference_characters": len(expenses[0]["Notes"]), "balances_in_cents": dict(balances)}


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--output", type=Path, default=Path("verified/android"))
    parser.add_argument("--reset", action="store_true", help="Clear only this emulator's app data before creating synthetic fixtures")
    args = parser.parse_args()
    for binary in ("adb", "pdfinfo", "pdftotext", "pdffonts", "pdftoppm"):
        if shutil.which(binary) is None:
            raise RuntimeError(f"Missing prerequisite: {binary}")
    require_emulator_root()
    progress("[SETUP] Root-capable emulator verified")
    args.output.mkdir(parents=True, exist_ok=True)
    ui = Ui(args.output)
    try:
        subprocess.run(["adb", "install", "-r", str(args.apk)], check=True, timeout=180)
        if args.reset:
            progress("[SETUP] Clear this emulator's previous synthetic app data")
            adb("shell", "pm", "clear", APP)
        adb("shell", "monkey", "-p", APP, "1")
        fixture(ui)
        invoice_pdf = export_pdf(ui, "طباعة التفاصيل PDF", "Invoice-")
        annual_pdf = export_pdf(ui, "طباعة جميع فواتير المزرعة", "Invoices-")
        ui.tap("الرئيسية")
        ui.find("سجل الزكاة")
        ui.find("30.00", exact=False)
        ui.find("399.00", exact=False)
        ui.find("171.00", exact=False)
        ui.find("تفاصيل التقسيم")
        ui.capture("dashboard")
        progress("[HOME] Owner 399, partner 171 and pending zakat 30 visible after sale")
        ui.tap("المزيد")
        ui.tap("تحديث التطبيق")
        ui.find("الإصدار المثبّت")
        ui.find("3.1.6", exact=False)
        ui.find("التحقق من التحديثات")
        ui.capture("updates")
        progress("[UPDATES] In-app update controls and installed version verified")
        ui.tap("المزيد")
        ui.tap("المحاسبة العامة")
        ui.find("ميزان المراجعة")
        ui.capture("ledger")
        ui.tap("المزيد")
        ui.tap("الأرشيف المحلي والملفات المقروءة")
        ui.find("يومي")
        ui.tap("شهري")
        ui.find("أرشفة أولية", exact=False)
        ui.capture("archive-month")
        ui.tap("حفظ التقارير تلقائيًا في التنزيلات", exact=False)
        ui.find("حفظ الآن")
        archive_pdf = export_pdf(ui, "مشاركة الفترة PDF", "Archive-")
        archive_text = subprocess.check_output(["pdftotext", "-layout", str(archive_pdf), "-"], text=True)
        assert "Noto" in subprocess.check_output(["pdffonts", str(archive_pdf)], text=True)
        assert len(re.findall(r"[\u0621-\u064a]", archive_text))>100
        archive_lines = ["".join(c for c in unicodedata.normalize("NFKC", line)
                                 if not c.isspace() and unicodedata.category(c) != "Cf")
                         for line in archive_text.splitlines()]
        for amount in ("625.00", "25.00", "30.00", "570.00", "200.00", "425.00"):
            assert any(re.search(r"(?<![0-9])" + re.escape(amount) + r"(?![0-9])", line)
                       for line in archive_lines), f"Missing archive value: {amount}"
        subprocess.run(["pdftoppm", "-f", "1", "-singlefile", "-scale-to", "1100", "-png", str(archive_pdf), str(ui.output / "archive-pdf")],check=True)
        for period in ("Daily", "Monthly"):
            paths = adb("shell","find",f"/sdcard/Download/AwadSoftArchive/{period}", "-name", "*.html").decode().splitlines()
            assert paths, period
            pages=[adb("exec-out","cat",path.strip()).decode() for path in paths]
            assert any("625" in page and "425" in page and "اسم المصروف" in page for page in pages)
            assert all("CreatedAt" not in page and "PasswordHash" not in page and "IsActive" not in page for page in pages)
        progress("[ARCHIVE] Android Daily and Monthly files, Arabic values, PDF and share sheet verified")
        database_evidence = verify_database(args.output)
        (args.output / "database-verification.json").write_text(json.dumps(database_evidence, ensure_ascii=False, indent=2))
        pdf_evidence = [verify_pdf(invoice_pdf, 2), verify_pdf(annual_pdf, 3)]
        evidence = {"apk": args.apk.name, "database": database_evidence, "pdfs": pdf_evidence}
        (args.output / "verification.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2))
        print(json.dumps(evidence, ensure_ascii=False, indent=2))
        print("Verified real Android UI invoice, persisted double entry, Arabic PDF contents, embedded fonts and page rendering.")
    except BaseException:
        ui.capture("failure")
        raise


if __name__ == "__main__":
    main()
