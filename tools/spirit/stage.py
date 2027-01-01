"""Reproduce the Spire Spirit v5 Ironclad overlay on SpireAdvisor v1.9.0.

model.py and tokenize.py follow jiely22's MIT-licensed SpireAdvisor PR #45,
commit 8d348c27f3b1a75b09181ad870bbd7f9a4d394da. infer.py restricts compatibility
to v5 and keeps strict checks for the catalog and card removal table.
The v5 vocabulary is from Roushelfy/spire-spirit v1.1.0. The exact matching
catalog comes from SpireHost's v0.115.0 export. Card IDs and names are unchanged.
"""
import hashlib
import json
from pathlib import Path
import sys


def generate(advisor: Path, name: str, spec: dict) -> bytes:
    source = (advisor / spec["from"]).read_text(encoding="utf-8")
    if name.endswith(".py"):
        if hashlib.sha256(source.encode()).hexdigest() == spec["sha256"]:
            return source.encode()
        if hashlib.sha256(source.encode()).hexdigest() != spec["base_sha256"]:
            raise ValueError(f"Expected SpireAdvisor v1.9.0 source for {name}")
        lines = source.splitlines(keepends=True)
        for edit in reversed(spec["edits"]):
            lines[edit["start"]:edit["stop"]] = edit["lines"]
        result = "".join(lines).encode()
        compile(result, name, "exec")
    else:
        data = json.loads(source)
        for edit in spec["edits"]:
            *parents, key = edit["path"]
            node = data
            for parent in parents:
                node = node[parent]
            if "append" in edit:
                node[key].extend(edit["append"])
            else:
                node[key] = edit["value"]
        result = (json.dumps(data, sort_keys=True, indent=1, ensure_ascii=False) + "\n").encode()
    if hashlib.sha256(result).hexdigest() != spec["sha256"]:
        raise ValueError(f"Unexpected Spire Spirit output for {name}")
    return result


def stage(advisor: Path) -> None:
    spec = json.loads(Path(__file__).with_name("v0115.json").read_bytes())
    outputs = {name: generate(advisor, name, row) for name, row in spec.items()}
    original = json.loads((advisor / "vocab/vocab.json").read_bytes())["categories"]
    newer = json.loads(outputs["vocab/v0115/vocab.json"])["categories"]
    for category, row in original.items():
        entries = row["entries"]
        if newer[category]["entries"][:len(entries)] != entries:
            raise ValueError(f"Incompatible v5 IDs in {category}")
    for name, data in outputs.items():
        path = advisor / name
        path.parent.mkdir(exist_ok=True, parents=True)
        path.write_bytes(data)


if __name__ == "__main__":
    stage(Path(sys.argv[1]))
