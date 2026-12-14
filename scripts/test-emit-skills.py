#!/usr/bin/env python3
"""Round-trip tests for the frontmatter quoting in scripts/emit-skills.py.

Run: python scripts/test-emit-skills.py

Plain asserts rather than a test framework — the skills job installs PyYAML and
nothing else, and this has to stay runnable on a bare `actions/setup-python`.
Keep scripts/emit-skills.ps1's ConvertTo-YamlScalar in lock-step with anything
changed here; the two emitters must produce byte-identical frontmatter.
"""
from __future__ import annotations

import shutil
import subprocess
import sys
from pathlib import Path

import yaml

sys.path.insert(0, str(Path(__file__).resolve().parent))

from importlib import import_module

emit = import_module("emit-skills")
frontmatter = import_module("check-skill-frontmatter")


def roundtrip(key: str, value: str) -> object:
    """Emit `key: value` the way the emitter would, then parse it back."""
    return yaml.safe_load(f"{key}: {emit.yaml_scalar(value)}")[key]


def check(value: str, why: str) -> None:
    got = roundtrip("description", value)
    assert got == value, f"{why}: {value!r} round-tripped to {got!r}"


# The #172 shape: a colon-space makes YAML read a nested mapping key and the
# whole frontmatter block stops parsing.
check(
    "D365 F&O X++ skill. Use when working in a D365 F&O X++ project: writing "
    "classes, tables, forms, or any AOT artifact.",
    "colon-space must survive",
)

# A space-hash starts a comment in a plain scalar and silently truncates the
# value — no parse error, just a shorter string.
check(
    "User intent mentions macros and #define.",
    "space-hash must survive",
)

# Values that are fine bare must stay bare, so the fix causes no regeneration
# churn across the 70+ committed skill files.
for bare in (
    "Author a Chain-of-Command extension in D365FO without duplicating wrappers.",
    'Use when the user asks to "wrap a method" or "add a CoC".',
    "Scaffold an AxForm using one of the nine canonical patterns (SimpleList, Dialog).",
    "Move data in and out of D365FO — DMF, dual-write, virtual entities.",
):
    assert emit.yaml_scalar(bare) == bare, f"unnecessarily quoted: {bare!r}"
    check(bare, "bare value must survive")

# Shapes YAML would read as a non-string, or lose entirely.
for tricky in (
    "yes",
    "null",
    "~",
    "  leading and trailing  ",
    "- looks like a sequence item",
    "*anchor-ish",
    "trailing colon:",
    "{ looks like a flow mapping }",
    "@reserved",
    "%directive",
    '"already quoted"',
    "back\\slash and \"quotes\"",
):
    got = roundtrip("description", tricky)
    assert got == tricky, f"tricky value {tricky!r} round-tripped to {got!r}"
    assert isinstance(got, str), f"{tricky!r} parsed as {type(got).__name__}"

# The emitted frontmatter block as a whole must parse, not just the one line.
description = "Covers X++ interop: CLRInterop and #define."
applies_when = "User mentions interop: .NET calls, or #macros."
block = "\n".join(
    [
        "name: some-topic",
        f"description: {emit.yaml_scalar(description)}",
        f"applies_when: {emit.yaml_scalar(applies_when)}",
    ]
)
parsed = yaml.safe_load(block)
assert parsed["name"] == "some-topic"
assert parsed["description"] == description
assert parsed["applies_when"] == applies_when

# Issue #216: a topic link is renamed per target, and only topic links are.
ids = {"system-objects", "xpp-class-authoring"}
src = "see [a](system-objects.md#kernel), [b](xpp-class-authoring.md), [c](other.md)"
assert emit.rewrite_topic_links(src, "copilot", ids) == (
    "see [a](system-objects.instructions.md#kernel), "
    "[b](xpp-class-authoring.instructions.md), [c](other.md)"
)
assert emit.rewrite_topic_links(src, "anthropic", ids) == (
    "see [a](../system-objects/SKILL.md#kernel), [b](../xpp-class-authoring/SKILL.md), [c](other.md)"
)
assert emit.rewrite_topic_links(src, "d365fo-cli", ids) == src

# ...and anything left pointing outside the emitted files is reported.
import tempfile

with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    skill = emit.emit_anthropic(
        {"id": "x++-class-authoring", "description": "Author X++ classes."},
        "# X++ classes\n",
        root,
    )
    assert skill.parent.name == "xpp-class-authoring"
    assert yaml.safe_load(emit.split_frontmatter(skill.read_text(encoding="utf-8"))[0])["name"] == "xpp-class-authoring"
    assert frontmatter.check(skill) == []
    for invalid_name in (
        "x++-class-authoring", "UpperCase", "has space", "under_score", "dot.name",
        "colon:name", "bad--name", "-leading", "trailing-", "x" * 65,
    ):
        skill.write_text(f"---\nname: {invalid_name}\ndescription: Author classes.\n---\n", encoding="utf-8")
        assert any("'name' must be" in problem for problem in frontmatter.check(skill)), invalid_name
    skill.write_text("---\nname: other-skill\ndescription: Author classes.\n---\n", encoding="utf-8")
    assert frontmatter.check(skill) == ["'name' must match the parent directory name"]
    for valid_name in ("xpp-class-authoring", "a", "x" * 64):
        valid_skill = root / valid_name / "SKILL.md"
        valid_skill.parent.mkdir(exist_ok=True)
        valid_skill.write_text(f"---\nname: {valid_name}\ndescription: Author classes.\n---\n", encoding="utf-8")
        assert frontmatter.check(valid_skill) == [], valid_name
    router = root / "SKILL.md"
    router.write_text("<!-- BEGIN references -->\n<!-- END references -->\n"
                      "<!-- BEGIN canon -->\n<!-- END canon -->\n", encoding="utf-8")
    emit.emit_skill_md(
        [{"id": "x++-class-authoring", "covers": "X++ classes"}],
        {canon_id: "rule" for canon_id, _ in emit.SKILL_CANON},
        router,
        "anthropic",
    )
    assert "../xpp-class-authoring/SKILL.md" in router.read_text(encoding="utf-8")
    (root / "copilot").mkdir()
    (root / "anthropic" / "a").mkdir(parents=True)
    (root / "d365fo-cli" / "references").mkdir(parents=True)
    (root / "copilot" / "a.instructions.md").write_text(
        "[ok](a.instructions.md) [url](https://example.com/x.md) [anchor](#h) [bad](../../docs/EXAMPLES.md)",
        encoding="utf-8",
    )
    (root / "anthropic" / "a" / "SKILL.md").write_text("[ok](../a/SKILL.md)", encoding="utf-8")
    problems = emit.check_links(root)
    assert problems == ["copilot/a.instructions.md: broken link '../../docs/EXAMPLES.md'"], problems

# The committed skills themselves must be clean.
assert emit.check_links(emit.OUT_ROOT) == [], emit.check_links(emit.OUT_ROOT)

shell = shutil.which("pwsh") or shutil.which("powershell")
if shell:
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        output = root / "skills"
        shutil.copytree(emit.OUT_ROOT, output)
        expected = {
            path.relative_to(output): path.read_text(encoding="utf-8")
            for path in output.rglob("*.md")
        }
        result = subprocess.run(
            [shell, "-NoProfile", "-File", str(emit.ROOT / "scripts" / "emit-skills.ps1"),
             "-Source", str(emit.SOURCE), "-OutRoot", str(output)],
            capture_output=True, text=True, encoding="utf-8", errors="replace", check=False,
        )
        assert result.returncode == 0, result.stdout + result.stderr
        actual = {
            path.relative_to(output): path.read_text(encoding="utf-8")
            for path in output.rglob("*.md")
        }
        assert actual.keys() == expected.keys(), "PowerShell emitter changed the generated file set"
        for path, text in expected.items():
            assert actual[path] == text, f"PowerShell emitter differs at {path}"
        assert emit.check_links(output) == []

        project = root / "project"
        installed = project / ".claude" / "skills"
        legacy = installed / "x++-class-authoring" / "SKILL.md"
        legacy.parent.mkdir(parents=True)
        current = output / "anthropic" / "xpp-class-authoring" / "SKILL.md"
        legacy_text = current.read_text(encoding="utf-8").replace(
            "name: xpp-class-authoring", "name: x++-class-authoring", 1)
        legacy.write_text(legacy_text, encoding="utf-8")
        unrelated = installed / "unrelated" / "SKILL.md"
        unrelated.parent.mkdir()
        unrelated_text = "---\nname: unrelated\ndescription: Use d365fo for project policy.\n---\nKeep this policy.\n"
        unrelated.write_text(unrelated_text, encoding="utf-8")
        result = subprocess.run(
            [shell, "-NoProfile", "-File", str(emit.ROOT / "scripts" / "Install-D365FoClaudeSkills.ps1"),
             "-CliRepo", str(emit.ROOT), "-XppRepo", str(project)],
            capture_output=True, text=True, encoding="utf-8", errors="replace", check=False,
        )
        assert result.returncode == 0, result.stdout + result.stderr
        assert unrelated.is_file(), "Installer removed an unrelated project skill"
        assert legacy.read_text(encoding="utf-8") == legacy_text
        assert "x++-class-authoring" in result.stdout + result.stderr
        assert frontmatter.check(installed / "xpp-class-authoring" / "SKILL.md") == []
        assert unrelated.read_text(encoding="utf-8") == unrelated_text
        assert (installed / "d365fo-cli" / "SKILL.md").is_file()

        # A second run removes a skill file the first run recorded and this version no longer
        # ships. The record has the format of `d365fo skills install` (SkillInstaller.Manifest).
        import json
        manifest_path = installed / ".d365fo-cli-skills.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        assert set(manifest) == {"Version", "Files"}, manifest.keys()
        assert "d365fo-cli/SKILL.md" in manifest["Files"]
        assert "x++-class-authoring/SKILL.md" not in manifest["Files"], "Record names a skill the installer did not write"
        assert "unrelated/SKILL.md" not in manifest["Files"], "Record names an unrelated project skill"
        retired = installed / "retired-topic" / "SKILL.md"
        retired.parent.mkdir()
        retired.write_text("---\nname: retired-topic\n---\nUse d365fo.\n", encoding="utf-8")
        outside = root / "outside.md"
        outside.write_text("keep", encoding="utf-8")
        manifest["Files"] += ["retired-topic/SKILL.md", "../../../outside.md"]
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        result = subprocess.run(
            [shell, "-NoProfile", "-File", str(emit.ROOT / "scripts" / "Install-D365FoClaudeSkills.ps1"),
             "-CliRepo", str(emit.ROOT), "-XppRepo", str(project)],
            capture_output=True, text=True, encoding="utf-8", errors="replace", check=False,
        )
        assert result.returncode == 0, result.stdout + result.stderr
        assert not retired.parent.exists(), "Installer kept a retired skill it recorded"
        assert outside.is_file(), "Installer followed a record entry outside the skills folder"
        assert unrelated.read_text(encoding="utf-8") == unrelated_text
        assert legacy.read_text(encoding="utf-8") == legacy_text
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        assert "retired-topic/SKILL.md" not in manifest["Files"]
    print("OK - PowerShell emitter content parity, Claude installer migration and retired-skill removal.")
else:
    print("SKIP - PowerShell emitter/installer checks require pwsh or powershell.")

print("OK — emit-skills frontmatter quoting round-trips; topic links resolve in every target.")
