"""Stage the WPF project inputs without flattening their relative paths."""

import argparse
import json
from pathlib import Path


# Keep the WPF resource paths relative to the staged project file.
SOURCE_TREES = (
    (".", "*", ".", {".cs", ".xaml", ".csproj", ".manifest"}),
    ("Workspaces", "**/*", "Workspaces", {".cs", ".xaml"}),
    ("Views", "**/*", "Views", {".cs", ".xaml"}),
    ("Controls", "**/*", "Controls", {".cs", ".xaml"}),
    ("Services", "**/*", "Services", {".cs"}),
    ("Models", "**/*", "Models", {".cs"}),
    ("Themes", "**/*", "Themes", {".xaml"}),
)


def stage_studio_source(source, destination, manifest):
    rules = json.loads(manifest.read_text(encoding="utf-8"))
    destination.mkdir()
    for source_dir, pattern, stage_dir, extensions in SOURCE_TREES:
        source_root = source / source_dir
        for path in sorted(source_root.glob(pattern)):
            relative = path.relative_to(source_root)
            if not path.is_file() or path.suffix not in extensions:
                continue
            if any(part.startswith(".") or part in {"obj", "bin"} for part in relative.parts):
                continue
            target = Path(stage_dir) / relative
            default_crlf, exceptions = rules.get(target.as_posix(), (False, []))
            exceptions = set(exceptions)
            lines = path.read_bytes().replace(b"\r\n", b"\n").split(b"\n")
            data = b"".join(
                line + (b"\r\n" if default_crlf != (index in exceptions) else b"\n")
                for index, line in enumerate(lines[:-1], 1)
            ) + lines[-1]
            output = destination / target
            output.parent.mkdir(parents=True, exist_ok=True)
            output.write_bytes(data)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("manifest", type=Path)
    args = parser.parse_args()
    stage_studio_source(args.source, args.destination, args.manifest)


if __name__ == "__main__":
    main()
