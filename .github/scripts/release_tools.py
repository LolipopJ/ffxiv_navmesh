#!/usr/bin/env python3
"""Helper utilities for the GitHub Actions release workflow."""

import argparse
import json
import re
import sys
import tempfile
import time
import zipfile
from pathlib import Path

LINK_RE = re.compile(r"^\[([^\]]+)\]:\s*(\S+)\s*$")
VERSION_HEADING_RE = re.compile(r"^## \[([^\]]+)\]")
CATEGORY_HEADING_RE = re.compile(r"^###\s+(.+?)\s*$")
TOP_BULLET_RE = re.compile(r"^[-*]\s+(.+?)\s*$")
NESTED_BULLET_RE = re.compile(r"^\s+[-*]\s+(.+?)\s*$")
START_MARKER = "<!-- changelog:start -->"
END_MARKER = "<!-- changelog:end -->"
LEGACY_ZH_START_MARKER = "<!-- changelog-zh:start -->"
LEGACY_ZH_END_MARKER = "<!-- changelog-zh:end -->"
DEFAULT_BRANCH = "master"
NO_CHANGE_EXIT_CODE = 10


def split_changelog_body_and_links(lines: list[str]) -> tuple[list[str], list[str]]:
    end_nonempty = len(lines) - 1
    while end_nonempty >= 0 and not lines[end_nonempty].strip():
        end_nonempty -= 1

    links_start = end_nonempty + 1
    while links_start > 0 and LINK_RE.match(lines[links_start - 1]):
        links_start -= 1

    return lines[:links_start], lines[links_start : end_nonempty + 1]


def bump_csproj(csproj_path: Path, version: str) -> None:
    text = csproj_path.read_text(encoding="utf-8")
    updated, count = re.subn(
        r"(<Version>)[^<]+(</Version>)",
        rf"\g<1>{version}\g<2>",
        text,
        count=1,
    )
    if count != 1:
        raise SystemExit(f"Expected 1 <Version> element in {csproj_path}, found {count}.")
    csproj_path.write_text(updated, encoding="utf-8", newline="\n")


def extract_changelog_section(changelog_path: Path, tag: str) -> str:
    lines = changelog_path.read_text(encoding="utf-8").splitlines()
    body_lines, _ = split_changelog_body_and_links(lines)

    heading_indices: list[tuple[int, str]] = []
    for i, line in enumerate(body_lines):
        match = VERSION_HEADING_RE.match(line.strip())
        if match:
            heading_indices.append((i, match.group(1)))

    sections: dict[str, str] = {}
    for idx, (start_i, label) in enumerate(heading_indices):
        end_i = heading_indices[idx + 1][0] if idx + 1 < len(heading_indices) else len(body_lines)
        content = body_lines[start_i + 1 : end_i]
        while content and not content[0].strip():
            content.pop(0)
        while content and not content[-1].strip():
            content.pop()
        sections[label] = "\n".join(content)

    section = sections.get(tag, "")
    if section:
        return section

    for label, content in sections.items():
        if label.lower() == "unreleased":
            return content
    return ""


def strip_inline_markdown(text: str) -> str:
    text = re.sub(r"\[([^\]]+)\]\([^)]+\)", r"\1", text)
    text = re.sub(r"`([^`]+)`", r"\1", text)
    text = re.sub(r"\*\*(.+?)\*\*", r"\1", text)
    text = re.sub(r"__(.+?)__", r"\1", text)
    text = re.sub(r"(?<!\*)\*([^*]+)\*(?!\*)", r"\1", text)
    return text.strip()


def format_dalamud_changelog(section_text: str) -> str:
    category: str | None = None
    output: list[str] = []

    for raw_line in section_text.splitlines():
        if not raw_line.strip():
            continue
        cat_match = CATEGORY_HEADING_RE.match(raw_line.strip())
        if cat_match:
            category = cat_match.group(1)
            continue
        top_match = TOP_BULLET_RE.match(raw_line)
        if top_match:
            item = strip_inline_markdown(top_match.group(1))
            output.append(f"{category}: {item}" if category else item)
            continue
        nested_match = NESTED_BULLET_RE.match(raw_line)
        if nested_match:
            item = strip_inline_markdown(nested_match.group(1))
            output.append(f"  - {item}")
            continue
        output.append(strip_inline_markdown(raw_line))

    return "\n".join(output)


def inject_manifest(
    zip_path: Path,
    changelog_path: Path,
    tag: str,
    changelog_zh_path: Path | None = None,
    manifest_name: str = "vnavmesh.json",
    last_update: int | None = None,
) -> None:
    parts: list[str] = []
    en_section = extract_changelog_section(changelog_path, tag)
    if en_section:
        en_text = format_dalamud_changelog(en_section)
        if en_text:
            parts.append(en_text)
    if changelog_zh_path is not None:
        zh_section = extract_changelog_section(changelog_zh_path, tag)
        if zh_section:
            zh_text = format_dalamud_changelog(zh_section)
            if zh_text:
                parts.append(zh_text)
    changelog_text = "\n\n".join(parts)
    timestamp = int(time.time()) if last_update is None else last_update

    found_manifest = False
    with tempfile.NamedTemporaryFile(dir=zip_path.parent, suffix=".zip", delete=False) as tmp:
        tmp_path = Path(tmp.name)

    try:
        with zipfile.ZipFile(zip_path, "r") as zin, zipfile.ZipFile(tmp_path, "w") as zout:
            for info in zin.infolist():
                data = zin.read(info)
                if info.filename == manifest_name:
                    found_manifest = True
                    manifest = json.loads(data.decode("utf-8"))
                    manifest["LastUpdate"] = timestamp
                    if changelog_text:
                        manifest["Changelog"] = changelog_text
                    data = (json.dumps(manifest, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
                zout.writestr(info, data)
        if not found_manifest:
            raise SystemExit(f"Expected {manifest_name} inside {zip_path}.")
        tmp_path.replace(zip_path)
    finally:
        tmp_path.unlink(missing_ok=True)

    sibling_manifest = zip_path.parent / manifest_name
    if sibling_manifest.is_file():
        manifest = json.loads(sibling_manifest.read_text(encoding="utf-8"))
        manifest["LastUpdate"] = timestamp
        if changelog_text:
            manifest["Changelog"] = changelog_text
        sibling_manifest.write_text(
            json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
            encoding="utf-8",
            newline="\n",
        )


def merge_release_notes(
    changelog_en_path: Path,
    changelog_zh_path: Path,
    tag: str,
    current_notes_path: Path,
    updated_notes_path: Path,
) -> int:
    en_section = extract_changelog_section(changelog_en_path, tag)
    zh_section = extract_changelog_section(changelog_zh_path, tag)

    sections: list[str] = []
    if en_section:
        sections.append(f"## Changelog\n\n{en_section}")
    if zh_section:
        sections.append(f"## 更新日志\n\n{zh_section}")
    if not sections:
        return NO_CHANGE_EXIT_CODE

    changelog_block = (
        f"{START_MARKER}\n"
        + "\n\n---\n\n".join(sections)
        + f"\n{END_MARKER}"
    )
    current_body = current_notes_path.read_text(encoding="utf-8")

    if START_MARKER in current_body and END_MARKER in current_body:
        pattern = re.compile(
            re.escape(START_MARKER) + r".*?" + re.escape(END_MARKER),
            re.DOTALL,
        )
        updated_body = pattern.sub(lambda _: changelog_block, current_body, count=1)
    else:
        base_body = current_body
        if LEGACY_ZH_START_MARKER in base_body and LEGACY_ZH_END_MARKER in base_body:
            legacy_pattern = re.compile(
                r"(?:\r?\n+---\r?\n+)?"
                + re.escape(LEGACY_ZH_START_MARKER)
                + r".*?"
                + re.escape(LEGACY_ZH_END_MARKER)
                + r"\s*",
                re.DOTALL,
            )
            base_body = legacy_pattern.sub("", base_body, count=1).strip()
        if base_body.strip():
            updated_body = changelog_block + "\n\n---\n\n" + base_body.lstrip("\r\n").rstrip() + "\n"
        else:
            updated_body = changelog_block + "\n"

    if updated_body == current_body:
        return NO_CHANGE_EXIT_CODE

    updated_notes_path.write_text(updated_body, encoding="utf-8", newline="\n")
    return 0


def roll_changelog(path: Path, tag: str, release_date: str, repo_url: str) -> None:
    lines = path.read_text(encoding="utf-8").splitlines()

    unreleased_idx = None
    for i, line in enumerate(lines):
        if line.strip().lower() == "## [unreleased]":
            unreleased_idx = i
            break
    if unreleased_idx is None:
        raise SystemExit(f"Expected '## [Unreleased]' heading in {path}.")

    body_lines, link_lines = split_changelog_body_and_links(lines)

    next_section_idx = None
    prev_tag = None
    already_released = False
    for i, line in enumerate(body_lines):
        if i <= unreleased_idx:
            continue
        match = VERSION_HEADING_RE.match(line.strip())
        if match:
            if next_section_idx is None:
                next_section_idx = i
                prev_tag = match.group(1)
            if match.group(1) == tag:
                already_released = True

    if not already_released:
        unreleased_end = next_section_idx if next_section_idx is not None else len(body_lines)
        unreleased_body = body_lines[unreleased_idx + 1 : unreleased_end]
        while unreleased_body and not unreleased_body[0].strip():
            unreleased_body.pop(0)
        while unreleased_body and not unreleased_body[-1].strip():
            unreleased_body.pop()

        new_section = [f"## [{tag}] - {release_date}"]
        if unreleased_body:
            new_section.append("")
            new_section.extend(unreleased_body)

        rest = body_lines[unreleased_end:]
        while rest and not rest[0].strip():
            rest.pop(0)

        updated_body = body_lines[: unreleased_idx + 1] + [""] + new_section
        if rest:
            updated_body.append("")
            updated_body.extend(rest)
        body_lines = updated_body

    parsed_links = []
    for line in link_lines:
        match = LINK_RE.match(line)
        if match:
            parsed_links.append((match.group(1), match.group(2)))

    if prev_tag is None:
        for label, url in parsed_links:
            if label.lower() == "unreleased":
                match = re.search(r"/compare/(.+?)\.\.\.", url)
                if match:
                    prev_tag = match.group(1)
                break

    if prev_tag == tag:
        prev_tag = None
        seen_tag = False
        for line in body_lines:
            match = VERSION_HEADING_RE.match(line.strip())
            if not match:
                continue
            if match.group(1) == tag:
                seen_tag = True
            elif seen_tag:
                prev_tag = match.group(1)
                break

    filtered_links = [
        (label, url)
        for label, url in parsed_links
        if label.lower() != "unreleased" and label != tag
    ]

    tag_url = f"{repo_url}/compare/{prev_tag}...{tag}" if prev_tag else f"{repo_url}/commits/{tag}"
    new_links = [
        ("unreleased", f"{repo_url}/compare/{tag}...{DEFAULT_BRANCH}"),
        (tag, tag_url),
    ] + filtered_links

    while body_lines and not body_lines[-1].strip():
        body_lines.pop()

    result_lines = body_lines + [""] + [f"[{k}]: {v}" for k, v in new_links]
    path.write_text("\n".join(result_lines) + "\n", encoding="utf-8", newline="\n")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Release workflow helper utilities.")
    subparsers = parser.add_subparsers(dest="command", required=True)

    p_bump = subparsers.add_parser("bump-csproj", help="Update <Version> in a .csproj file.")
    p_bump.add_argument("csproj", type=Path)
    p_bump.add_argument("version")

    p_inject = subparsers.add_parser(
        "inject-manifest",
        help="Inject plain-text Changelog summary and LastUpdate into the packaged plugin manifest.",
    )
    p_inject.add_argument("zip_path", type=Path)
    p_inject.add_argument("changelog", type=Path)
    p_inject.add_argument("tag")
    p_inject.add_argument("--changelog-zh", type=Path, default=None)
    p_inject.add_argument("--manifest-name", default="vnavmesh.json")
    p_inject.add_argument("--last-update", type=int, default=None)

    p_notes = subparsers.add_parser(
        "merge-release-notes",
        help="Prepend or update English-then-Chinese changelog sections in GitHub Release notes.",
    )
    p_notes.add_argument("changelog_en", type=Path)
    p_notes.add_argument("changelog_zh", type=Path)
    p_notes.add_argument("tag")
    p_notes.add_argument("current_notes", type=Path)
    p_notes.add_argument("updated_notes", type=Path)

    p_roll = subparsers.add_parser(
        "roll-changelogs",
        help="Roll [Unreleased] entries into a released version section in one or more changelogs.",
    )
    p_roll.add_argument("tag")
    p_roll.add_argument("release_date")
    p_roll.add_argument("repo_url")
    p_roll.add_argument("changelogs", nargs="+", type=Path)

    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    if args.command == "bump-csproj":
        bump_csproj(args.csproj, args.version)
        return 0
    if args.command == "inject-manifest":
        inject_manifest(
            args.zip_path,
            args.changelog,
            args.tag,
            changelog_zh_path=args.changelog_zh,
            manifest_name=args.manifest_name,
            last_update=args.last_update,
        )
        return 0
    if args.command == "merge-release-notes":
        return merge_release_notes(
            args.changelog_en,
            args.changelog_zh,
            args.tag,
            args.current_notes,
            args.updated_notes,
        )
    if args.command == "roll-changelogs":
        repo_url = args.repo_url.rstrip("/")
        for changelog in args.changelogs:
            roll_changelog(changelog, args.tag, args.release_date, repo_url)
        return 0
    return 2


if __name__ == "__main__":
    sys.exit(main())
