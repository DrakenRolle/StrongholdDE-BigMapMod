#!/bin/sh
# Re-run the whole analysis pipeline (after a game update or a change to the tools), then build and test.
set -e
cd "$(dirname "$0")"
rm -f ../work/aligned_*.pkl
python step1_stats.py | tail -5 | head -2
python step2_match.py | grep -E "S1DE functions matched"
python flow.py | tail -2 | cut -c1-110
python step2b_fnmatch.py | tail -1
python step6_consts.py | head -1
python step4_anchors.py | grep -E "order-preserving"
python step6b_unaligned.py | tail -1
python step6c_tlike.py | tail -1
python step6d_shape.py | head -2
python divscan.py cmp | head -3
sh rebuild.sh
