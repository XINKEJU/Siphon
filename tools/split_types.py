"""Split a multi-type grab-bag .cs file into domain files, one chunk per type.

Every top-level type (class/record/struct/enum at column 0) moves intact,
with its preceding doc/banner comments, to exactly one target file. Any
unassigned type fails loudly. Header (usings + file-scoped namespace) is
copied into each output.

Usage: python split_types.py <source.cs> <split-spec.json> <out-dir>

Spec keys: using_count, namespace, file_map (type name -> output file name
without .cs), skeleton_delete (optional bool: delete source after split).
"""
import json
import re
import sys
from pathlib import Path

TYPE_RE = re.compile(
    r"^(?:public|internal|private|protected|sealed|static|abstract|partial)\b"
    r"[^;{]*\b(class|record|struct|enum)\s+([A-Za-z_]\w*)"
)
COMMENT_RE = re.compile(r"^\s*(///|//)")


def main() -> None:
    source = Path(sys.argv[1]).resolve()
    spec = json.loads(Path(sys.argv[2]).read_text(encoding="utf-8"))
    out_dir = Path(sys.argv[3]).resolve()

    lines = source.read_text(encoding="utf-8").splitlines(keepends=True)
    n = len(lines)

    # 1. Top-level type declarations and their names.
    decls = []  # (line0, name)
    for i, ln in enumerate(lines):
        m = TYPE_RE.match(ln)
        if m:
            decls.append((i, m.group(2)))

    if not decls:
        sys.exit("no top-level types found")

    # 2. Extend each block upward over contiguous comments; block spans to
    # the start of the next block's comments (blank lines between types are
    # dropped).
    blocks = []  # (name, text)
    for idx, (d0, name) in enumerate(decls):
        top = d0
        while top - 1 >= 0 and COMMENT_RE.match(lines[top - 1]):
            top -= 1
        end0 = decls[idx + 1][0] if idx + 1 < len(decls) else n
        # Trim the trailing blank separator lines between types.
        chunk = lines[top:end0]
        while chunk and chunk[-1].strip() == "":
            chunk.pop()
        blocks.append((name, "".join(chunk)))

    # 3. Assign groups.
    file_map: dict[str, str] = spec["file_map"]
    groups: dict[str, list[str]] = {}
    unassigned = []
    for name, text in blocks:
        target = file_map.get(name)
        if target is None:
            unassigned.append(name)
            continue
        groups.setdefault(target, []).append(text)

    if unassigned:
        print("UNASSIGNED types:")
        for nm in unassigned:
            print(f"  {nm}")
        sys.exit(1)

    # 4. Emit files (source deleted only after every output is written).
    header = "".join(lines[: spec["using_count"]]) + spec["namespace"] + "\n\n"
    out_dir.mkdir(parents=True, exist_ok=True)
    written = {}
    for target, chunks in groups.items():
        text = header + "\n\n".join(chunks) + "\n"
        path = out_dir / (target + ".cs")
        path.write_text(text, encoding="utf-8")
        written[path.name] = len(text.splitlines())

    if spec.get("delete_source"):
        source.unlink()
        written[source.name] = "deleted"

    for k, v in sorted(written.items(), key=lambda kv: str(kv[1]), reverse=True):
        print(f"{v!s:>8}  {k}")


if __name__ == "__main__":
    main()
