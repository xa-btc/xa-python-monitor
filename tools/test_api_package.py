"""Isolated checks for update rollback, locked files and client URL restrictions."""

import contextlib
import ctypes
import importlib.util
import io
import json
import os
from pathlib import Path
import sys
import tempfile
from unittest.mock import patch


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def run():
    sys.dont_write_bytecode = True
    project = Path(__file__).resolve().parents[1]
    updater = load("monitor_update", project / "2. Update and Run.py")
    checks = []
    with tempfile.TemporaryDirectory(prefix="PythonMonitor-update-checks-") as temporary:
        root = Path(temporary).resolve()
        candidate, release = root / "staging" / updater.CANDIDATE_DIRECTORY, root / "release"
        candidate.mkdir(parents=True)
        release.mkdir()
        names = ("PythonMonitor.exe", "PythonMonitor.dll")
        for name in names:
            (candidate / name).write_bytes(("new " + name).encode())
            (release / name).write_bytes(("old " + name).encode())
        (release / "retain.txt").write_text("preserve")
        manifest = {"schemaVersion": 1, "product": "Python Monitor", "files": {name: updater.digest(candidate / name) for name in names}}
        manifest_path = candidate / updater.MANIFEST_FILENAME

        def save():
            manifest_path.write_text(json.dumps(manifest))

        save()
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_void_p]
        kernel.CreateFileW.restype = ctypes.c_void_p
        kernel.CloseHandle.argtypes = [ctypes.c_void_p]
        handle = kernel.CreateFileW(str(release / "PythonMonitor.exe"), 0x80000000, 0, None, 3, 0x80, None)
        assert handle != ctypes.c_void_p(-1).value
        try:
            try:
                updater.deploy(root, start=False)
            except RuntimeError as error:
                assert "still has release files open" in str(error)
            else:
                raise AssertionError("Locked file accepted")
            assert not (root / "backups").exists()
        finally:
            kernel.CloseHandle(handle)
        assert (release / "PythonMonitor.exe").read_bytes().startswith(b"old")
        checks.append("Locked files are rejected before changing the release or creating a backup")
        manifest["files"]["PythonMonitor.dll"] = "0" * 64
        save()
        try:
            updater.deploy(root, start=False)
        except ValueError:
            checks.append("Tampered candidate hashes are rejected")
        else:
            raise AssertionError("Tampered file accepted")
        manifest["files"]["PythonMonitor.dll"] = updater.digest(candidate / "PythonMonitor.dll")
        manifest["files"]["../../outside.txt"] = "0" * 64
        save()
        try:
            updater.deploy(root, start=False)
        except ValueError:
            checks.append("Manifest path traversal is rejected")
        else:
            raise AssertionError("Traversal accepted")
        del manifest["files"]["../../outside.txt"]
        save()
        original_copy = updater.shutil.copy2

        def interrupted(source, destination, *args, **kwargs):
            if Path(source).resolve() == (candidate / "PythonMonitor.dll").resolve():
                raise OSError("Synthetic interrupted copy")
            return original_copy(source, destination, *args, **kwargs)

        with patch.object(updater.shutil, "copy2", side_effect=interrupted):
            try:
                updater.deploy(root, start=False)
            except OSError:
                pass
            else:
                raise AssertionError("Copy interruption ignored")
        assert all((release / name).read_bytes().startswith(b"old") for name in names)
        checks.append("Interrupted copy restores the previous executable and DLL")
        with contextlib.redirect_stdout(io.StringIO()):
            updater.deploy(root, start=False)
        assert all(updater.digest(release / name) == value for name, value in manifest["files"].items())
        assert (release / "retain.txt").read_text() == "preserve"
        assert len(list((root / "backups").iterdir())) == 2
        checks.append("Successful install verifies runtime hashes, backs up the release and preserves unrelated files")
    client = load("monitor_client", project / "tools/monitor_api.py")
    with tempfile.TemporaryDirectory(prefix="PythonMonitor-client-checks-") as temporary:
        path = Path(temporary) / "connection.json"
        for url in ("https://example.invalid", "http://localhost:123", "http://127.0.0.1:123/path", "http://127.0.0.1:123?secret=test"):
            path.write_text(json.dumps({"schemaVersion": 1, "baseUrl": url, "token": "0" * 64}))
            try:
                client.load_connection(path)
            except ValueError:
                pass
            else:
                raise AssertionError("Unsafe credential URL accepted")
    checks.append("Client refuses remote, ambiguous and non-base credential destinations")
    with tempfile.TemporaryDirectory(prefix="PythonMonitor-tuning-checks-") as temporary:
        path = Path(temporary) / "settings.json"
        profile = {"Id": "local-id", "Script": "C:\\test\\worker.py", "MonitorInactivity": True, "AutoStart": True, "RedactValues": ["test-only-private-value"]}
        original = {"Profiles": [profile], "ProtectedWebhook": "test-only-protected", "Recovery": {"RestartOnExit": True}}
        path.write_text(json.dumps(original))
        plan = {"schemaVersion": 1, "profiles": [{"id": "local-id", "script": profile["Script"], "before": {"MonitorInactivity": True}, "changes": {"MonitorInactivity": False}}]}
        before, after, count = updater.prepare_tuning(path, plan)
        tuned = json.loads(after)
        assert count == 1 and path.read_bytes() == before and not tuned["Profiles"][0]["MonitorInactivity"]
        assert tuned["Profiles"][0]["AutoStart"] and tuned["Profiles"][0]["RedactValues"] == profile["RedactValues"] and tuned["Recovery"] == original["Recovery"] and tuned["ProtectedWebhook"] == original["ProtectedWebhook"]
        checks.append("Guarded health tuning preserves startup choices, secrets, global recovery and the original settings file")
        path.write_bytes(after)
        assert updater.prepare_tuning(path, plan)[2] == 0
        checks.append("Reapplying the same health tuning is idempotent")
        plan["profiles"][0]["before"]["MonitorInactivity"] = "outdated"
        path.write_text(json.dumps(original))
        try:
            updater.prepare_tuning(path, plan)
        except ValueError:
            checks.append("Health tuning refuses to overwrite settings changed since preparation")
        else:
            raise AssertionError("Stale tuning accepted")
        plan["profiles"][0]["changes"] = {"AutoStart": False}
        plan["profiles"][0]["before"] = {"AutoStart": True}
        try:
            updater.prepare_tuning(path, plan)
        except ValueError:
            checks.append("Health tuning cannot modify startup selections or other unsupported fields")
        else:
            raise AssertionError("Unauthorized field accepted")
    with tempfile.TemporaryDirectory(prefix="PythonMonitor-tuned-install-") as temporary:
        root = Path(temporary)
        candidate = root / "staging" / updater.CANDIDATE_DIRECTORY
        candidate.mkdir(parents=True)
        local = root / "local"
        settings_path = local / "Python Monitor" / "settings.json"
        settings_path.parent.mkdir(parents=True)
        original = {"Profiles": [{"Id": "test-id", "Script": "C:\\test\\worker.py", "MonitorInactivity": True, "AutoStart": True}], "ProtectedWebhook": "test-only-protected"}
        settings_path.write_text(json.dumps(original))
        original_bytes = settings_path.read_bytes()
        plan = {"schemaVersion": 1, "profiles": [{"id": "test-id", "script": "C:\\test\\worker.py", "before": {"MonitorInactivity": None}, "changes": {"MonitorInactivity": False}}]}
        plan_path = root / "xapr" / "upgrade-profile-tuning.json"
        plan_path.parent.mkdir()
        plan_path.write_text(json.dumps(plan))
        for name in ("PythonMonitor.exe", "PythonMonitor.dll"):
            (candidate / name).write_bytes(b"disposable fixture")
        manifest = {"schemaVersion": 1, "product": "XA Python Monitor", "files": {p.name: updater.digest(p) for p in candidate.iterdir()}, "tuningPlanSha256": updater.digest(plan_path)}
        (candidate / updater.MANIFEST_FILENAME).write_text(json.dumps(manifest))
        with patch.dict(os.environ, {"LOCALAPPDATA": str(local)}), contextlib.redirect_stdout(io.StringIO()):
            updater.deploy(root, start=False)
        tuned = json.loads(settings_path.read_text())
        assert not tuned["Profiles"][0]["MonitorInactivity"] and tuned["Profiles"][0]["AutoStart"]
        private_backup = list((root / "xapr" / "settings-backups").glob("*.json"))
        assert len(private_backup) == 1 and private_backup[0].read_bytes() == original_bytes
        checks.append("Complete staged install applies guarded tuning with a private exact settings backup and preserves startup choices")
        tuned["AppliedHealthTuning"] = [manifest["tuningPlanSha256"]]
        tuned["Profiles"][0]["MonitorInactivity"] = True
        settings_path.write_text(json.dumps(tuned))
        saved_bytes = settings_path.read_bytes()
        before, after, count = updater.prepare_tuning(settings_path, plan, manifest["tuningPlanSha256"])
        assert count == 0 and before == after == saved_bytes
        checks.append("Previously applied plan hashes preserve later deliberate user health edits during reinstall")
    return {"passed": True, "checks": checks}


if __name__ == "__main__":
    print(json.dumps(run(), indent=2))
