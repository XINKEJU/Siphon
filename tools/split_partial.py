"""Split a huge WinUI partial-class code-behind into domain partial files.

Mechanical, behavior-preserving: every member block (with its XML docs and
attributes) moves intact to exactly one target file. Assertions fail loudly
if any member is left ungrouped, so nothing can be silently dropped.

Usage: python split_partial.py <source.cs> <split-spec.json> <out-dir>
"""
import json
import re
import sys
from pathlib import Path

MEMBER_RE = re.compile(r"^    (?:public|private|internal|protected)\b")
DOC_RE = re.compile(r"^\s*(///|//|\[)")


def member_name(line: str) -> str:
    m = re.search(r"([A-Za-z_]\w*)\s*\(", line)
    if m:
        return m.group(1)
    tokens = re.findall(r"[A-Za-z_]\w*", line)
    return tokens[-1] if tokens else "?"


def main() -> None:
    source = Path(sys.argv[1]).resolve()
    spec = json.loads(Path(sys.argv[2]).read_text(encoding="utf-8"))
    out_dir = Path(sys.argv[3]).resolve()

    lines = source.read_text(encoding="utf-8").splitlines(keepends=True)
    n = len(lines)

    # 1. Collect member start lines.
    starts = [i for i, ln in enumerate(lines) if MEMBER_RE.match(ln)]

    # 2. Extend each block upward over doc comments / attributes.
    blocks = []  # (start0, name)
    for s in starts:
        top = s
        while top - 1 >= 0 and DOC_RE.match(lines[top - 1]) and not MEMBER_RE.match(lines[top - 1]):
            top -= 1
        blocks.append((top, s, member_name(lines[s])))

    # 3. Assign groups: range rules first, then explicit line lists.
    def group_for(line1: int, name: str) -> str | None:
        for g, pairs in spec.get("ranges", {}).items():
            for lo, hi in pairs:
                if lo <= line1 <= hi:
                    return g
        for g, names in spec.get("names", {}).items():
            if name in names:
                return g
        return None

    skeleton = spec["skeleton"]
    groups: dict[str, list[str]] = {g: [] for g in list(spec["ranges"]) + list(spec["names"])}
    groups[skeleton] = []
    unassigned = []

    prev_end0 = 0  # exclusive end of previous block (0-based), header before it
    header = lines[: blocks[0][0]] if blocks else lines

    block_chunks = []  # (group, chunk_lines, includes_eof)
    for idx, (top0, s0, name) in enumerate(blocks):
        end0 = blocks[idx + 1][0] if idx + 1 < len(blocks) else n
        g = group_for(s0 + 1, name)
        if g is None:
            unassigned.append((s0 + 1, name))
            g = skeleton
        chunk = lines[top0:end0]
        groups[g].append("".join(chunk).rstrip("\n"))
        block_chunks.append((g, chunk, idx == len(blocks) - 1))

    if unassigned:
        print("UNASSIGNED members:")
        for ln, nm in unassigned:
            print(f"  line {ln}: {nm}")
        sys.exit(1)

    # 4. Emit files. Writes happen bottom-up: group files first, skeleton
    # (which OVERWRITES the source) strictly last, so a failure above leaves
    # the original file untouched.
    usings = "".join(lines[: spec["using_count"]])
    ns_line = spec["namespace"]
    decl = spec["declaration"]

    def file_text(group: str, body: list[str]) -> str:
        parts = [usings, ns_line, "\n", decl, "{\n"]
        parts.extend(seg + "\n" for seg in body)
        text = "".join(parts)
        # A group whose last member is the file's final member already carries
        # the class-closing brace; others need it appended.
        if not eof_group or eof_group != group:
            text += "}\n"
        return text

    out_dir.mkdir(parents=True, exist_ok=True)

    eof_group = block_chunks[-1][0] if block_chunks else None

    skel_body = groups[skeleton]
    skel = "".join(lines[: blocks[0][0]]) + "\n".join(skel_body)
    for replacement in spec.get("replace_in_header", []):
        skel = skel.replace(replacement["from"], replacement["to"])
    if eof_group != skeleton:
        # The file-final member (which carries the class-closing brace) went to
        # another group; the skeleton still needs its own closing brace.
        skel += "\n}\n"

    written = {}
    for g, body in groups.items():
        if g == skeleton or not body:
            continue
        target = out_dir / (spec["file_prefix"] + g + ".cs")
        text = file_text(g, body)
        target.write_text(text, encoding="utf-8")
        written[target.name] = len(text.splitlines())

    (source.parent / (source.stem + ".cs")).write_text(skel, encoding="utf-8")
    written[source.name] = len(skel.splitlines())

    for k, v in sorted(written.items()):
        print(f"{v:6d}  {k}")


if __name__ == "__main__":
    main()
