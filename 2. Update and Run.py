"""Install the validated XA Python Monitor update after exiting its tray application."""

import argparse
import ctypes
import csv
from ctypes import wintypes
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

CANDIDATE_DIRECTORY = "xa-python-monitor-0.3.4-20261130"
MANIFEST_FILENAME = "release-manifest.json"
TUNING_FIELDS = {"MonitorInactivity", "ErrorContains", "ErrorIgnoreContains", "TransientErrorContains", "ErrorRecoveryContains", "ErrorGroupContains", "SilenceSeconds", "StartupGraceSeconds", "ProgressContains"}
TUNING_DEFAULTS = {"MonitorInactivity": True, "ErrorIgnoreContains": [], "TransientErrorContains": [], "ErrorRecoveryContains": [], "ErrorGroupContains": [], "StartupGraceSeconds": 120, "ProgressContains": ""}


def prepare_tuning(settings_path, plan, plan_hash=None):
    """Prepare a targeted, idempotent settings edit without changing any files."""
    if plan.get("schemaVersion") != 1 or not isinstance(plan.get("profiles"), list):
        raise ValueError("Invalid local tuning plan.")
    original = settings_path.read_bytes()
    settings = json.loads(original.decode("utf-8-sig"))
    if plan_hash is not None and plan_hash in settings.get("AppliedHealthTuning", []):
        return original, original, 0
    profiles = {item["Id"]: item for item in settings.get("Profiles", [])}
    changes = 0
    for entry in plan["profiles"]:
        profile = profiles.get(entry["id"])
        if profile is None or os.path.normcase(profile["Script"]) != os.path.normcase(entry["script"]):
            raise ValueError("A tuning target no longer matches the saved profiles. Review the local tuning plan before updating.")
        if not set(entry["changes"]).issubset(TUNING_FIELDS) or set(entry["before"]) != set(entry["changes"]):
            raise ValueError("The tuning plan contains unsupported or unguarded changes.")
        for name, value in entry["changes"].items():
            current = profile.get(name, TUNING_DEFAULTS.get(name))
            if current == value:
                continue
            expected = entry["before"][name]
            if expected is None and name in TUNING_DEFAULTS:
                expected = TUNING_DEFAULTS[name]
            if current != expected:
                raise ValueError(f"A profile's {name} changed since tuning was prepared. Review the tuning plan.")
            if name == "MonitorInactivity":
                valid = type(value) is bool
            elif name in ("SilenceSeconds", "StartupGraceSeconds"):
                valid = type(value) is int and (0 if name == "StartupGraceSeconds" else 5) <= value <= 604800
            elif name == "ProgressContains":
                valid = isinstance(value, str)
            else:
                valid = isinstance(value, list) and all(isinstance(item, str) for item in value)
            if not valid:
                raise ValueError("A tuning field has an invalid value.")
            profile[name] = value
            changes += 1
    return original, (json.dumps(settings, indent=2, ensure_ascii=False) + "\n").encode("utf-8"), changes


def contained(root, relative):
    path = (root / relative).resolve()
    try:
        path.relative_to(root.resolve())
    except ValueError:
        raise ValueError("The candidate manifest contains an unsafe file path.") from None
    if not relative or Path(relative).is_absolute():
        raise ValueError("The candidate manifest contains an unsafe file path.")
    return path


def digest(path):
    with path.open("rb") as stream:
        result = hashlib.sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(block)
        return result.hexdigest()


def require_unlocked(path):
    if not path.exists():
        return
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    kernel.CreateFileW.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    handle = kernel.CreateFileW(str(path), 0xC0000000, 0, None, 3, 0x80, None)
    if handle == ctypes.c_void_p(-1).value:
        error = ctypes.get_last_error()
        if error in (32, 33):
            raise RuntimeError("XA Python Monitor still has release files open. Exit it through its tray menu, then run this updater again. No files were changed.")
        raise OSError(error, "Cannot update release files with this Windows account", str(path))
    kernel.CloseHandle(handle)


def deploy(project, start=True):
    project = project.resolve()
    candidate = project / "staging" / CANDIDATE_DIRECTORY
    release = project / "release"
    manifest_path = candidate / MANIFEST_FILENAME
    if not manifest_path.is_file():
        raise FileNotFoundError('No prepared update is staged. Run python "1. Build.py" to build this source checkout.')
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    if manifest.get("product") not in ("XA Python Monitor", "Python Monitor") or manifest.get("schemaVersion") != 1 or not isinstance(manifest.get("files"), dict):
        raise ValueError("The validated release manifest is invalid.")
    if "PythonMonitor.exe" not in manifest["files"] or "PythonMonitor.dll" not in manifest["files"]:
        raise ValueError("The validated candidate is incomplete.")
    files = []
    for relative, expected in manifest["files"].items():
        source, destination = contained(candidate, relative), contained(release, relative)
        if not source.is_file() or digest(source) != expected:
            raise ValueError(f"Candidate verification failed: {relative}. Rebuild and validate before updating.")
        files.append((relative, source, destination))
    # Check every destination before creating a backup or writing any release file.
    for _, _, destination in files:
        require_unlocked(destination)
    tuning = None
    settings_path = Path(os.environ.get("LOCALAPPDATA", "")) / "Python Monitor" / "settings.json"
    plan_path = project / "xapr" / "upgrade-profile-tuning.json"
    if "tuningPlanSha256" in manifest:
        if not plan_path.is_file() or digest(plan_path) != manifest["tuningPlanSha256"]:
            raise ValueError("The prepared profile tuning plan is missing or changed.")
        if not settings_path.is_file():
            raise ValueError("Saved profiles were not found for this Windows account. Run this updater in the account that owns the monitor.")
        require_unlocked(settings_path)
        tuning = prepare_tuning(settings_path, json.loads(plan_path.read_text(encoding="utf-8-sig")), manifest["tuningPlanSha256"])
    backup = project / "backups" / ("release-before-update-" + datetime.now().strftime("%Y%m%d-%H%M%S-%f"))
    if release.exists():
        shutil.copytree(release, backup, copy_function=shutil.copy2)
    attempted = []
    settings_written = False
    try:
        for relative, source, destination in files:
            destination.parent.mkdir(parents=True, exist_ok=True)
            attempted.append((relative, destination))
            shutil.copy2(source, destination)
            if digest(destination) != manifest["files"][relative]:
                raise OSError(f"Deployed file verification failed: {relative}")
        if tuning and tuning[2]:
            if settings_path.read_bytes() != tuning[0]:
                raise ValueError("Saved settings changed during the update. No profile tuning was applied.")
            private_directory = project / "xapr" / "settings-backups"
            private_directory.mkdir(parents=True, exist_ok=True)
            identity = subprocess.run(["whoami", "/user", "/fo", "csv", "/nh"], check=True, capture_output=True, text=True)
            sid = next(csv.reader(identity.stdout.splitlines()))[-1]
            if not sid.startswith("S-1-"):
                raise ValueError("Cannot identify the Windows account for a private settings backup.")
            subprocess.run(["icacls", str(private_directory), "/inheritance:r", "/grant:r", "*" + sid + ":(OI)(CI)F"], check=True, capture_output=True)
            private_backup = private_directory / ("settings-before-update-" + datetime.now().strftime("%Y%m%d-%H%M%S-%f") + ".json")
            private_backup.write_bytes(tuning[0])
            temporary = settings_path.with_suffix(".json.update-tmp")
            temporary.write_bytes(tuning[1])
            os.replace(temporary, settings_path)
            settings_written = True
            if settings_path.read_bytes() != tuning[1]:
                raise OSError("Saved profile tuning verification failed.")
    except Exception as original:
        failures = []
        if settings_written:
            try:
                settings_path.write_bytes(tuning[0])
            except OSError:
                failures.append("settings.json (private backup under xapr)")
        for relative, destination in attempted:
            previous = contained(backup, relative)
            try:
                if previous.exists():
                    shutil.copy2(previous, destination)
                elif destination.exists():
                    destination.unlink()
            except OSError:
                failures.append(relative)
        if failures:
            raise RuntimeError(f"Update failed and these files need restoration from {backup}: {', '.join(failures)}") from original
        raise
    print(f"Installed and verified {len(files)} files: {release / 'PythonMonitor.exe'}")
    if backup.exists():
        print(f"Previous release preserved: {backup}")
    if tuning:
        print(f"Applied {tuning[2]} guarded health-setting changes. Startup selections and recovery policy were preserved.")
    if start:
        os.startfile(str(release / "PythonMonitor.exe"))
        print("Opened XA Python Monitor. Only scripts selected with the recycle button launch automatically.")
    return release


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--no-start", action="store_true", help="Install without opening the dashboard")
    parser.add_argument("--no-pause", action="store_true", help="Close immediately after completion")
    args = parser.parse_args(argv)
    result = 0
    try:
        if os.name != "nt":
            raise RuntimeError("XA Python Monitor requires Windows.")
        deploy(Path(__file__).resolve().parent, start=not args.no_start)
    except Exception as error:
        result = 1
        print(f"UPDATE NOT INSTALLED: {error}", file=sys.stderr)
    if not args.no_pause:
        try:
            input("Press Enter to close...")
        except EOFError:
            pass
    return result


if __name__ == "__main__":
    raise SystemExit(main())
