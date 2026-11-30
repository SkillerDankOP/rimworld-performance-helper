import hashlib
import json
import re
import sys
from pathlib import Path
from xml.dom import minidom

ROOT = Path(__file__).resolve().parent.parent
MOD = ROOT / "Mod"
MODELS = {"engagement_model.json": "engagement_contract.json", "colony_predictor.json": "colony_contract.json"}


def files_and_about(problems):
    for path in sorted(MOD.rglob("*.xml")):
        try:
            minidom.parse(str(path))
        except Exception as error:
            problems.append(f"{path.relative_to(ROOT)}: {error}")
    for path in sorted(MOD.rglob("*.json")):
        try:
            json.loads(path.read_text(encoding="utf-8-sig"))
        except ValueError as error:
            problems.append(f"{path.relative_to(ROOT)}: {error}")
    for path in sorted(MOD.rglob("*.dll")):
        problems.append(f"{path.relative_to(ROOT)}: build output is not committed")
    about = (MOD / "About" / "About.xml").read_text(encoding="utf-8-sig")
    for field in ("name", "packageId", "author", "modVersion"):
        if not re.search(rf"<{field}>[^<]+</{field}>", about):
            problems.append(f"About.xml: {field} missing")
    if "<li>1.7</li>" not in about:
        problems.append("About.xml: supportedVersions lacks 1.7")


def class_body(source, name):
    match = re.search(r"\bclass\s+" + name + r"\b[^{]*\{", source)
    if not match:
        return None
    depth, start = 1, match.end()
    for index in range(start, len(source)):
        depth += {"{": 1, "}": -1}.get(source[index], 0)
        if depth == 0:
            return source[start:index]
    return None


def pascal(snake):
    return "".join(part[:1].upper() + part[1:] for part in snake.split("_"))


def minds_contracts(problems):
    data = MOD / "Minds"
    concerns_file = ROOT / "Source" / "Colony" / "Concerns.cs"
    if not data.is_dir() or not concerns_file.exists():
        return
    for model, contract in MODELS.items():
        if (data / model).exists():
            recorded = json.loads((data / model).read_text(encoding="utf-8-sig")).get("contract_hash", "").lower()
            actual = hashlib.sha256((data / contract).read_bytes().replace(b"\r\n", b"\n")).hexdigest()
            if recorded != actual:
                problems.append(f"{model}: trained on another {contract}")
    concerns = concerns_file.read_text(encoding="utf-8")
    journal = (ROOT / "Source" / "Colony" / "DecisionJournal.cs").read_text(encoding="utf-8")
    body = class_body(concerns, "ConcernInputs")
    listed = re.search(r"static\s+readonly\s+string\[\]\s+Kinds\s*=\s*\{([^}]*)\}", concerns)
    accepted = re.search(r"Concerns\.Kinds((?:\s*\.Append\(\s*Concerns\.\w+\s*\))*)", journal)
    if body is None or not listed or not accepted:
        problems.append("Concerns.cs or DecisionJournal.cs: concern kinds not found")
        return
    fields = {name: kind for kind, name in re.findall(r"^\s*public\s+(?!static\b|const\b|readonly\b)([\w.<>\[\]?]+)\s+(\w+)\s*(?:=[^;]*)?;", body, re.M)}
    consts = dict(re.findall(r'public\s+const\s+string\s+(\w+)\s*=\s*"([^"]*)"\s*;', concerns))
    names = [n.strip() for n in listed.group(1).split(",") if n.strip()] + re.findall(r"Concerns\.(\w+)", accepted.group(1))
    expected = {consts[n] for n in names if n in consts}
    problems += [f"Concerns.Kinds names {n}, which is no const" for n in names if n not in consts]
    contract = json.loads((data / "colony_contract.json").read_text(encoding="utf-8-sig"))
    bindings = (contract.get("concern_outcomes") or {}).get("bindings")
    if not isinstance(bindings, dict):
        problems.append("colony_contract.json: concern_outcomes.bindings missing")
        return
    problems += [f"concern_outcomes.bindings lacks kind {k}" for k in sorted(expected - set(bindings))]
    problems += [f"concern_outcomes.bindings.{k} is no concern kind" for k in sorted(set(bindings) - expected)]
    for kind, binding in sorted(bindings.items()):
        for item in (binding or {}).get("inputs") or []:
            field = pascal((item or {}).get("input") or "")
            if field not in fields:
                problems.append(f"concern_outcomes.bindings.{kind}: no ConcernInputs field {field}")


def main():
    problems = []
    files_and_about(problems)
    minds_contracts(problems)
    for problem in problems:
        print(problem)
    print(f"check: {'FAIL ' + str(len(problems)) + ' problem(s)' if problems else 'ok'}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
