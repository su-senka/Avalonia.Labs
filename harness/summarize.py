#!/usr/bin/env python3
"""summarize.py <results dir> <expectations.json>

Results are files named <os>__<slug>.txt with RESULT lines, and a targets.txt mapping slug -> ref.
Writes a markdown report to stdout and exits 1 if:
- a sanity check, or a check of an already merged fix, fails anywhere,
- a fix branch doesn't pass its own checks,
- a harness step failed (build, crash, timeout).
A fix check that passes on upstream main means the harness didn't reproduce the bug: reported, not fatal.
"""
import json, pathlib, sys

results_dir, exp_file = pathlib.Path(sys.argv[1]), sys.argv[2]
exp = json.load(open(exp_file))
sanity, merged, fixes = set(exp["sanity"]), set(exp.get("merged", [])), exp["fixes"]
deferred = set(exp.get("deferred", []))
owner = {check: branch for branch, checks in fixes.items() for check in checks}

targets = {}
for line in (results_dir / "targets.txt").read_text().splitlines():
    slug, ref = line.split(" ", 1)
    targets[slug] = ref

results = {}  # (slug, check) -> (status, detail)
for f in sorted(results_dir.glob("*__*.txt")):
    machine, slug = f.stem.split("__", 1)  # mac runs on arm64 and x64: macarm64__main.txt; linux on two releases: linux2404__main.txt
    suffix = next((machine[len(o):] for o in ("mac", "linux") if machine.startswith(o) and machine != o), "")
    for line in f.read_text(encoding="utf-8", errors="replace").splitlines():
        if not line.startswith("RESULT "):
            continue
        parts = line.split(" ", 3)
        check = parts[1] + (f"@{suffix}" if suffix else "")
        results[(slug, check)] = (parts[2], parts[3] if len(parts) > 3 else "")

problems, notes = [], []
for machine in ("mac", "win", "linux"):
    if not any(f.name.startswith(machine) for f in results_dir.glob("*__*.txt")):
        problems.append(f"- no {machine} results at all (job didn't run or didn't get a runner)")
checks = sorted({c for _, c in results})
slugs = [s for s in targets if any(k[0] == s for k in results)]

def verdict(slug, check, status):
    ref = targets[slug]
    check = check.split("@", 1)[0]
    if check.startswith("harness."):
        return "error"
    if check in sanity:
        return "ok" if status == "PASS" else "error"
    if check in merged:
        return "ok" if status == "PASS" else ("skipped" if status == "SKIP" else "error")
    if check in deferred:
        return "reproduced" if ref == "main" and status == "FAIL" else "info"
    if ref == "main":
        if check in owner:
            return "reproduced" if status == "FAIL" else ("skipped" if status == "SKIP" else "not reproduced")
        return "info"
    if owner.get(check) == ref or (ref == "ci/all-fixes" and check in owner):
        return "fixed" if status == "PASS" else ("skipped" if status == "SKIP" else "error")
    return "info"

icons = {"ok": "pass", "fixed": "**fixed**", "reproduced": "bug", "not reproduced": "not reproduced", "error": "**FAIL**", "skipped": "skip", "info": ""}
print("| check | owner | " + " | ".join(f"`{targets[s]}`" for s in slugs) + " |")
print("|---|---|" + "---|" * len(slugs))
for check in checks:
    row = []
    for s in slugs:
        if (s, check) not in results:
            row.append("")
            continue
        status, detail = results[(s, check)]
        v = verdict(s, check, status)
        row.append(f"{status} {icons[v]}".strip())
        if v == "error":
            problems.append(f"- `{targets[s]}` {check}: {status} {detail}")
        elif v in ("not reproduced", "skipped"):
            notes.append(f"- `{targets[s]}` {check}: {v}: {detail}")
    base = check.split("@", 1)[0]
    print(f"| {check} | {'sanity' if base in sanity else 'deferred' if base in deferred else owner.get(base, '')} | " + " | ".join(row) + " |")

print("\n### Details\n")
for (s, check), (status, detail) in sorted(results.items()):
    print(f"- `{targets[s]}` {check}: {status} {detail}")
if notes:
    print("\n### Notes\n" + "\n".join(notes))
if problems:
    print("\n### Problems\n" + "\n".join(problems))
sys.exit(1 if problems else 0)
