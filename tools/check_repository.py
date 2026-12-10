"""Verify that generated files and local data stay outside the Git index."""

from pathlib import Path, PurePosixPath
import subprocess
import sys


ROOT = Path(__file__).resolve().parents[1]
LOCAL_DIRECTORIES = {".vs", ".idea", "bin", "obj", "recordings", ".scratch", ".artifacts", ".worktrees"}
LOCAL_NAMES = {".env"}
LOCAL_SUFFIXES = {".lnk", ".vbo", ".user"}
SYNTHETIC_INPUTS = ("chassismastertestsuite.tests", "fixtures")
IGNORE_SAMPLES = (".scratch/check.txt", ".artifacts/check.zip", ".worktrees/check/.git", ".env",
                  "Recordings/check.csv", "check.vbo", "check.lnk", "obj/check.dll")


def is_local(path):
    file = PurePosixPath(path.lower())
    if file.parts == ("recordings", ".gitkeep"):
        return False
    if SYNTHETIC_INPUTS and file.parts[:-1] == SYNTHETIC_INPUTS and file.suffix == ".vbo":
        return False
    return (any(part in LOCAL_DIRECTORIES for part in file.parts[:-1])
            or file.name in LOCAL_NAMES or file.suffix in LOCAL_SUFFIXES)


def git_paths(*arguments, input=None):
    result = subprocess.run(["git", "-C", str(ROOT), *arguments], input=input,
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=False)
    allowed = (0, 1) if arguments[0] == "check-ignore" else (0,)
    if result.returncode not in allowed:
        raise RuntimeError(result.stderr.decode("utf-8", errors="replace").strip())
    return set(result.stdout.decode("utf-8").split("\0")) - {""}


def main():
    tracked = git_paths("ls-files", "--cached", "-z")
    examples = "\0".join(IGNORE_SAMPLES) + "\0"
    ignored = git_paths("check-ignore", "--no-index", "--stdin", "-z", input=examples.encode("utf-8"))
    errors = [f"{path}: local file is tracked" for path in sorted(tracked) if is_local(path)]
    errors.extend(f"{path}: local file is not ignored" for path in IGNORE_SAMPLES if path not in ignored)
    if SYNTHETIC_INPUTS:
        fixture = "ChassisMasterTestSuite.Tests/Fixtures/repository-policy-fixture.vbo"
        if git_paths("check-ignore", "--no-index", "--stdin", "-z", input=(fixture + "\0").encode("utf-8")):
            errors.append(f"{fixture}: synthetic regression fixtures are excluded")
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    print("PASS tracked paths and Git ignore rules")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, RuntimeError) as error:
        sys.exit(f"Repository check failed: {error}")
