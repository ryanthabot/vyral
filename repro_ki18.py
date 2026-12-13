#!/usr/bin/env python3
"""Reproduction probe for KI-18 (issue #255).

Desired end state: inert stub TriggerEngine/ActionDispatcher/ActionContext
removed, no DI/boot references, no tests/docs presenting them as live.
This probe FAILS (exit 1) while the stubs are still present.
"""
import pathlib, re, sys

root = pathlib.Path(__file__).resolve().parent
fails = []

def check(name, ok, detail=""):
    status = "PASS" if ok else "FAIL"
    print(f"[{status}] {name} {detail}")
    if not ok:
        fails.append(name)

core = root / "VyralBot/src/VyralBot.Core"
ui_app = root / "VyralBot/src/VyralBot.UI/App.xaml.cs"

stub_files = [
    core / "Services/TriggerEngine/TriggerEngine.cs",
    core / "Services/TriggerEngine/ITriggerEngine.cs",
    core / "Services/ActionDispatcher/ActionDispatcher.cs",
    core / "Services/ActionDispatcher/IActionDispatcher.cs",
    core / "Models/ActionContext.cs",
]
for p in stub_files:
    check(f"stub removed: {p.relative_to(root)}", not p.exists())

if (core / "Services/TriggerEngine/TriggerEngine.cs").exists():
    t = (core / "Services/TriggerEngine/TriggerEngine.cs").read_text(encoding="utf-8", errors="ignore")
    print("  evidence: TriggerEngine TODO-match:", "TODO: Match event to triggers" in t,
          "| ActiveTriggerCount=0:", "ActiveTriggerCount = 0" in t,
          "| placeholder GUID:", "Guid.NewGuid()" in t)

if (core / "Services/ActionDispatcher/ActionDispatcher.cs").exists():
    a = (core / "Services/ActionDispatcher/ActionDispatcher.cs").read_text(encoding="utf-8", errors="ignore")
    print("  evidence: ActionDispatcher simulate:", "simulate action execution" in a,
          "| Task.Delay(100):", "Task.Delay(100" in a)

app = ui_app.read_text(encoding="utf-8", errors="ignore") if ui_app.exists() else ""
check("App.xaml.cs: no TriggerEngine/ActionDispatcher using", "Services.TriggerEngine" not in app and "Services.ActionDispatcher" not in app)
check("App.xaml.cs: no DI registration", "AddSingleton<IActionDispatcher" not in app and "AddSingleton<ITriggerEngine" not in app)
check("App.xaml.cs: no boot start", "GetRequiredService<ITriggerEngine>" not in app)

# production consumers in src/ (excluding the stub files themselves & comment-only hits)
pat = re.compile(r"\b(ITriggerEngine|IActionDispatcher|TriggerEngine|ActionDispatcher|ActionContext)\b")
consumers = []
src = root / "VyralBot/src"
for p in src.rglob("*.cs"):
    if any(s in str(p) for s in ("TriggerEngine.cs", "ITriggerEngine.cs", "ActionDispatcher.cs", "IActionDispatcher.cs", "ActionContext.cs")):
        continue
    txt = p.read_text(encoding="utf-8", errors="ignore")
    for i, line in enumerate(txt.splitlines(), 1):
        if pat.search(line) and not line.strip().startswith("//"):
            consumers.append(f"{p.relative_to(root)}:{i}: {line.strip()}")
print("  production consumers outside stubs/App:", consumers[:10])
check("no production consumers outside stubs", len(consumers) == 0, f"({len(consumers)} found)")

print()
if fails:
    print(f"REPRODUCED: {len(fails)} check(s) failed -> inert stubs still present (KI-18)")
    sys.exit(1)
print("OK: stubs removed")
