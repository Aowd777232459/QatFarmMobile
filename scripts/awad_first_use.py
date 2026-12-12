#!/usr/bin/env python3
"""Remove shipped default credentials from the composed app's models and seeds."""
from pathlib import Path
import re
import sys
base = Path(sys.argv[1])
db = base / 'Data/MobileDb.cs'
s = db.read_text(encoding='utf-8')
seed = re.compile(r'(?m)^        if \(await db\.Table<AppUser>\(\)\.CountAsync\(\) == 0\)\n        \{\n.*?^        \}\n\n', re.DOTALL)
s, changed = seed.subn('', s, count=1)
if not changed and 'Qat@2026#ChangeMe' in s:
    raise SystemExit('Could not remove legacy seeded user')
db.write_text(s, encoding='utf-8')
models = base / 'Models/ViewModels.cs'
s = models.read_text(encoding='utf-8')
s, count = re.subn(r'(public sealed class LoginModel\s*\{).*?(\n\})',
    r'\1\n    public string Email { get; set; } = string.Empty;\n    public string Password { get; set; } = string.Empty;\2', s, count=1, flags=re.DOTALL)
if count != 1: raise SystemExit('LoginModel is missing')
models.write_text(s, encoding='utf-8')

# Keep the native launcher and startup screen consistent with the web shell.
project = base / 'QatFarm.Mobile.csproj'
s = project.read_text(encoding='utf-8')
s = re.sub(r'<ApplicationTitle>.*?</ApplicationTitle>', '<ApplicationTitle>عواد سوفت</ApplicationTitle>', s, count=1)
s = s.replace('Color="#073D2A"', 'Color="#222129"')
project.write_text(s, encoding='utf-8')
