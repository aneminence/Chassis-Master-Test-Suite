"""Remove expired, task-scoped Windows verification snapshots after a successful run."""

import os
from datetime import date
from pathlib import Path
import re
import shutil
import stat


TASK = re.compile(r"CMTS-([0-9]{8})-[0-9a-f]{16}")


def redirected(path):
    info = path.lstat()
    return stat.S_ISLNK(info.st_mode) or bool(
        getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    )


def contains_protected_files(directory):
    pending = [directory]
    while pending:
        with os.scandir(pending.pop()) as entries:
            for entry in entries:
                path = Path(entry.path)
                if redirected(path) or path.name.lower() == "recordings" or path.suffix.lower() == ".vbo":
                    return True
                if entry.is_dir(follow_symlinks=False):
                    pending.append(path)
    return False


def prune(repo, today):
    verification = repo / ".artifacts" / "verification"
    if redirected(verification.parent) or redirected(verification):
        raise ValueError(f"Expected a local verification directory: {verification}")
    for item in verification.iterdir():
        match = TASK.fullmatch(item.name)
        if not match or match[1] >= today.strftime("%Y%m%d") or redirected(item) or not item.is_dir():
            continue
        if item.resolve().parent != verification.resolve() or contains_protected_files(item):
            print(f"Retained protected snapshot: {item.name}")
            continue
        shutil.rmtree(item)
        print(f"Removed expired verification snapshot: {item.name}")


if __name__ == "__main__":
    prune(Path(__file__).resolve().parents[1], date.today())
