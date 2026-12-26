"""Transfer one exact Release/Debug output tree without repeated dependency bytes."""

import argparse
import hashlib
import json
import shutil
from pathlib import Path, PurePosixPath


def digest(path):
    value = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            value.update(chunk)
    return value.hexdigest()


def pack(workspace, bundle, revision, configuration):
    blobs = bundle / "blobs"
    blobs.mkdir(parents=True, exist_ok=False)
    files = {}
    roots = sorted(workspace.glob(f"src/*/bin/{configuration}"))
    if (workspace / "artifacts/tooling").exists():
        roots.append(workspace / "artifacts/tooling")
    for root in roots:
        for path in sorted(root.rglob("*")):
            if not path.is_file():
                continue
            key = digest(path)
            blob = blobs / key
            if not blob.exists():
                shutil.copyfile(path, blob)
            files[path.relative_to(workspace).as_posix()] = key

    if not files:
        raise ValueError(f"No {configuration} outputs found.")
    (bundle / "manifest.json").write_text(
        json.dumps({"revision": revision, "configuration": configuration, "files": files}, sort_keys=True),
        encoding="utf-8",
    )
    print(f"Packed {len(files)} files into {len(list(blobs.iterdir()))} unique blobs.")


def restore(workspace, bundle, revision, configuration):
    manifest = json.loads((bundle / "manifest.json").read_text(encoding="utf-8"))
    if manifest["revision"] != revision or manifest.get("configuration", "Release") != configuration or not manifest["files"]:
        raise ValueError(f"{configuration} artifact does not match the requested revision.")

    checked = set()
    for name, key in manifest["files"].items():
        relative = PurePosixPath(name)
        if relative.is_absolute() or ".." in relative.parts or "\\" in name or ":" in name:
            raise ValueError(f"Invalid Release output path: {name}")
        if len(key) != 64 or any(char not in "0123456789abcdef" for char in key):
            raise ValueError(f"Invalid Release blob key: {key}")
        blob = bundle / "blobs" / key
        if key not in checked:
            if digest(blob) != key:
                raise ValueError(f"Corrupt Release blob: {key}")
            checked.add(key)

        destination = workspace.joinpath(*relative.parts)
        destination.parent.mkdir(parents=True, exist_ok=True)
        # Copies are independent: a test must not mutate another output via a hardlink.
        shutil.copyfile(blob, destination)

    print(f"Restored {len(manifest['files'])} files from {len(checked)} unique blobs.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("pack", "restore"))
    parser.add_argument("bundle", type=Path)
    parser.add_argument("revision")
    parser.add_argument("configuration", nargs="?", default="Release", choices=("Release", "Debug"))
    args = parser.parse_args()
    action = pack if args.operation == "pack" else restore
    action(Path.cwd(), args.bundle, args.revision, args.configuration)


if __name__ == "__main__":
    main()
