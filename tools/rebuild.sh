#!/bin/sh
# layout -> sites -> patch table -> test DLLs (N=400 relocation check and N=800)
set -e
cd "$(dirname "$0")"
python step7_symbols.py | head -1
python step8_layout.py | sed -n '/growing intervals/p'
python step9_sites.py | tail -1 | cut -c1-230
# ../test holds the test engines: copies of the game's engine DLL, the original one as the reference of the checks below
mkdir -p ../test
[ -f ../test/SH_orig.dll ] || python -c "import pelib, shutil; shutil.copyfile(pelib.S1_DLL, '../test/SH_orig.dll')"
python build_patch.py 800 ../test/SH_800.dll | tail -1 | cut -c1-250
# the same table in the form the mod reads (patch/patch_table.bin)
python export_table.py | head -1 | cut -c1-200
python - <<'PYEOF'
import json
import build_patch as bp
bp.apply(json.load(open('../patch/patch_table.json')), 400, '../test/SH_400.dll')
PYEOF
cd ..
echo "--- N=400 must match original digest:"
python tools/harness.py test/SH_orig.dll new 400 40 | tail -1
python tools/harness.py test/SH_400.dll new 400 40 | tail -1
echo '--- N=800:'
python tools/harness.py test/SH_800.dll new 800 30 2>&1 | grep -E 'CRASH|   r|return|new map|ticks done|digest' | cut -c1-520
