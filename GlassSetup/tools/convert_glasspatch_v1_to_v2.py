#!/usr/bin/env python3
"""Convert a glasspatch/1 document to glasspatch/2.

Rules (stage 7 of docs/plans/glassui-studio-refactor-plan.md):

- ``schema`` -> glasspatch/2; document ``arch`` and process
  ``arch``/``product``/``version``/``sha256`` are dropped (process
  matching is by exe name only).
- ``match.match`` is dropped; ``prefix`` rules are NOT converted —
  the converter reports them and exits 1 (manual review required).
- ``hooks.background`` -> ``sessions.paint``; ``hooks.text`` ->
  ``sessions.getdc``. The old runtime enabled every hook in both paint
  and GetDC sessions, so both groups are duplicated into ``paint`` and
  ``getdc`` to preserve behavior. ``sessions.postpaint`` and
  ``sessions.compatdc`` start empty.
- Modes: ``opaqueBlack`` -> ``black``, ``alphaBrush`` -> ``opaqueBrush``;
  text ``alphaText`` is dropped (text is opaque by default).
- ``caller.match`` ``stack`` -> ``direct`` (with a warning; ``stack``
  returns when hook bodies start checking call depth).
- Kinds Wtl_PropertyGrid / Wtl_InplacePropertyEdit /
  Wtl_InplacePropertyList / Wtl_SplitterWindow and roles Tray / Ignored
  become Other/Custom (patch-only windows).
- ``gdi32!GradientFill`` -> ``msimg32!GradientFill``.
- Condition fields the v2 catalog does not allow for an API are dropped
  with a warning (e.g. theme fields on FillRect).

Usage: convert_glasspatch_v1_to_v2.py input.glasspatch [output.glasspatch]
Without an output path the result is printed to stdout.
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

REMOVED_KINDS = {
    "Wtl_PropertyGrid",
    "Wtl_InplacePropertyEdit",
    "Wtl_InplacePropertyList",
    "Wtl_SplitterWindow",
}
REMOVED_ROLES = {"Tray", "Ignored"}

# Mirrors GlassShared/include/GlassPatchApiCatalog.h: allowed condition
# fields per API ("flags", "theme", "opaqueFill", "clip", "glyph").
ALLOWED_CONDITIONS: dict[str, set[str]] = {
    "user32!FillRect": set(),
    "gdi32!PatBlt": set(),
    "uxtheme!DrawThemeBackground": {"theme"},
    "msimg32!GradientFill": set(),
    "user32!DrawTextW": {"flags", "opaqueFill"},
    "user32!DrawTextA": {"flags", "opaqueFill"},
    "user32!DrawTextExW": {"flags", "opaqueFill"},
    "user32!DrawTextExA": {"flags", "opaqueFill"},
    "uxtheme!DrawThemeText": {"flags", "theme"},
    "uxtheme!DrawThemeTextEx": {"flags", "theme"},
    "gdi32!TextOutW": {"opaqueFill"},
    "gdi32!TextOutA": {"opaqueFill"},
    "gdi32!ExtTextOutW": {"flags", "opaqueFill", "clip", "glyph"},
    "gdi32!ExtTextOutA": {"flags", "opaqueFill", "clip", "glyph"},
    "gdi32!TabbedTextOutW": {"flags", "opaqueFill"},
    "gdi32!TabbedTextOutA": {"flags", "opaqueFill"},
}
FIELD_TO_GROUP = {
    "requireFlag": "flags",
    "forbidFlag": "flags",
    "themePart": "theme",
    "themeState": "theme",
    "opaqueFill": "opaqueFill",
    "clipOffset": "clip",
    "glyphIndexUseWindowText": "glyph",
}
MODE_MAP = {"opaqueBlack": "black", "alphaBrush": "opaqueBrush"}


def convert(doc: dict, warnings: list[str]) -> dict:
    if doc.get("schema") != "glasspatch/1":
        raise ValueError(f"expected glasspatch/1, got {doc.get('schema')!r}")

    out: dict = {
        "schema": "glasspatch/2",
        "id": doc["id"],
        "name": doc["name"],
    }
    if doc.get("description"):
        out["description"] = doc["description"]
    out["scope"] = doc.get("scope", "process")
    process = doc.get("process")
    if out["scope"] == "process":
        if not process or not process.get("exe"):
            raise ValueError("scope 'process' requires process.exe")
        out["process"] = {"exe": process["exe"]}
    elif process:
        raise ValueError("scope 'all' must not have a process object")

    rules = []
    for rule in doc.get("rules", []):
        match = rule.get("match", {})
        if str(match.get("match", "exact")).lower() == "prefix":
            raise ValueError(
                f"prefix rule for class {match.get('class')!r} requires manual review"
            )
        new_match: dict = {"class": match["class"]}
        if match.get("parentClass"):
            new_match["parentClass"] = match["parentClass"]
        if "popup" in match:
            new_match["popup"] = match["popup"]
        if "styleMask" in match:
            new_match["styleMask"] = match["styleMask"]

        classify = rule.get("classify", {})
        role, kind = classify.get("role", "Control"), classify.get("kind", "Unknown")
        if kind in REMOVED_KINDS or role in REMOVED_ROLES:
            warnings.append(
                f"classify {role}/{kind} -> Other/Custom (patch-only window)"
            )
            role, kind = "Other", "Custom"
        new_classify = {"role": role, "kind": kind}

        sessions: dict[str, list[dict]] = {
            "paint": [], "postpaint": [], "getdc": [], "compatdc": [],
        }
        hooks = rule.get("hooks", {})
        for group, key in (("background", "paint"), ("text", "getdc")):
            for hook in hooks.get(group, []):
                api = hook.get("api", "")
                if api == "gdi32!GradientFill":
                    api = "msimg32!GradientFill"
                if api not in ALLOWED_CONDITIONS:
                    warnings.append(f"unknown hook api {api!r} kept as-is")
                caller = hook.get("caller", {})
                if str(caller.get("match", "direct")).lower() == "stack":
                    warnings.append(
                        f"caller.match stack -> direct for {api} (maxDepth dropped)"
                    )
                new_hook: dict = {"api": api}
                if group == "background":
                    new_hook["mode"] = MODE_MAP.get(hook.get("mode", ""), hook.get("mode", "black"))
                new_hook["caller"] = {
                    "module": caller.get("module", ""),
                    "match": "direct",
                }
                conditions = hook.get("conditions")
                if conditions:
                    kept: dict = {}
                    allowed = ALLOWED_CONDITIONS.get(api, set())
                    for field, value in conditions.items():
                        if FIELD_TO_GROUP.get(field) in allowed:
                            kept[field] = value
                        else:
                            warnings.append(
                                f"condition {field} dropped for {api} (not in v2 catalog)"
                            )
                    if kept:
                        new_hook["conditions"] = kept
                # Old runtime enabled every hook in both paint and GetDC
                # sessions; duplicate to preserve behavior.
                sessions["paint"].append(dict(new_hook))
                sessions["getdc"].append(dict(new_hook))

        rules.append({
            "match": new_match,
            "classify": new_classify,
            "sessions": sessions,
            "origin": rule.get("origin", "manual"),
            "verified": rule.get("verified", False),
        })
    out["rules"] = rules
    if doc.get("notes"):
        out["notes"] = doc["notes"]
    return out


def main(argv: list[str]) -> int:
    if len(argv) not in (2, 3):
        print(__doc__, file=sys.stderr)
        return 2
    source = Path(argv[1])
    try:
        doc = json.loads(source.read_text(encoding="utf-8"))
        warnings: list[str] = []
        converted = convert(doc, warnings)
    except (OSError, ValueError, KeyError) as exc:
        print(f"conversion failed: {exc}", file=sys.stderr)
        return 1
    for warning in warnings:
        print(f"warning: {warning}", file=sys.stderr)
    text = json.dumps(converted, ensure_ascii=False, indent=2) + "\n"
    if len(argv) == 3:
        Path(argv[2]).write_text(text, encoding="utf-8")
    else:
        print(text, end="")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
