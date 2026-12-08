"""Leave-one-out search for inferred site groups that break the N=400 relocation equivalence."""
import json, os, subprocess, sys, collections, io, contextlib
import build_patch as bp
t = json.load(open('../patch/patch_table.json'))
def run(skip):
    os.environ["BIGMAP_SKIP"] = skip
    with contextlib.redirect_stdout(io.StringIO()):
        bp.apply(t, 400, '../test/SH_400b.dll')
    out = subprocess.run([sys.executable, 'harness.py', '../test/SH_400b.dll', 'new', '400', '40'], capture_output=True, text=True).stdout
    return out.strip().splitlines()[-1] if out.strip() else "CRASH"
ref = subprocess.run([sys.executable, 'harness.py', '../test/SH_orig.dll', 'new', '400', '40'], capture_output=True, text=True).stdout.strip().splitlines()[-1]
tags = sorted(set(x[7] for x in t["addr"] if "inferred" in x[7]))
print("inferred groups:", len(tags), " all active:", "OK" if run("") == ref else "DIFF")
# greedy: find a minimal set of groups to drop
bad = []
def ok(dropped):
    return run(",".join(dropped)) == ref if dropped else run("") == ref
# binary search style: split tags into halves to locate culprits (assumes few culprits)
def find(cands, dropped):
    """return list of culprits within cands given that dropping all of cands (plus dropped) makes it OK"""
    if len(cands) == 1:
        return cands
    half = len(cands) // 2
    a, b = cands[:half], cands[half:]
    if ok(dropped + a):
        return find(a, dropped)
    if ok(dropped + b):
        return find(b, dropped)
    ca = find(a, dropped + b)
    cb = find(b, dropped + ca)
    return ca + cb
kinds = collections.defaultdict(list)
for tg in tags:
    kinds[tg.split(":")[0]].append(tg)
for k, lst in kinds.items():
    print("  drop all %-20s (%d groups): %s" % (k, len(lst), "OK" if ok(lst) else "DIFF"))
if ok(tags):
    print("culprits:", find(tags, []))
else:
    print("dropping every inferred group does not restore equivalence - some inferred groups are required")
absg = kinds["abs-inferred"]
single = [g for g in absg if ok([g])]
print("abs-inferred groups whose removal alone restores equivalence:", single)
if not single:
    # which groups are required: removing them from the all-dropped... test each group alone on top of none
    need = []
    for g in absg:
        others = [o for o in absg if o != g]
        # only g active among abs-inferred
        pass
    # greedy removal: drop groups one by one, keep the drop if the tile digest gets "closer" is not measurable; fall back to pairs
    import itertools
    for a_, b_ in itertools.combinations(absg, 2):
        if ok([a_, b_]):
            print("pair restores equivalence:", a_, b_)
            break
