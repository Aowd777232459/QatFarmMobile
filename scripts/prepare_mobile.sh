#!/usr/bin/env bash
# Materialize the versioned source archive and tracked mobile overlay.
set -euo pipefail
base="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="$(realpath -m "$1")"
mkdir -p "$out"
if [[ -n "$(find "$out" -mindepth 1 -maxdepth 1 -print -quit)" ]]; then
  echo "Destination must be empty: $out" >&2
  exit 1
fi
unzip -q "$base/QatFarmMobile_Source_1.2.1_FIXED.zip" '*/QatFarm.Mobile/*' -d "$out"
app="$out/QatFarmMobile_Android/QatFarm.Mobile"
test -f "$app/QatFarm.Mobile.csproj"
cp -r "$base/mobile/." "$app/"
python3 "$base/scripts/upgrade_invoice_1_5.py" "$app" >&2
python3 "$base/scripts/upgrade_farm_invoices.py" "$app" >&2
python3 "$base/scripts/awad_atomic_invoices.py" "$app" >&2
python3 "$base/scripts/awad_zakat_safety.py" "$app" >&2
python3 "$base/scripts/awad_first_use.py" "$app" >&2
cp "$base/templates/InvoiceEdit.razor" "$base/templates/InvoiceEdit.razor.css" "$app/Components/Pages/"
printf '%s\n' "$app/QatFarm.Mobile.csproj"

