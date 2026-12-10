"""Disposable Windows checks for build output lock preflight; no real publish."""

import contextlib
import ctypes
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from unittest.mock import patch


def run():
    sys.dont_write_bytecode = True
    project = Path(__file__).resolve().parents[1]
    source = project / "1. Build.py"
    spec = importlib.util.spec_from_file_location("monitor_build", source)
    build = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(build)
    checks = []
    with tempfile.TemporaryDirectory(prefix="PythonMonitor-build-preflight-") as temporary:
        root = Path(temporary).resolve()
        release = root / "release"
        build.require_unlocked_release(release)
        assert not release.exists()
        checks.append("Missing release is accepted without creating output")
        (release / "nested").mkdir(parents=True)
        files = {release / "PythonMonitor.exe": b"existing app", release / "nested" / "runtime.dll": b"existing runtime"}
        for path, data in files.items():
            path.write_bytes(data)
        build.require_unlocked_release(release)
        assert all(path.read_bytes() == data for path, data in files.items())
        checks.append("Unlocked nested release files are accepted without changing their contents")

        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_void_p]
        kernel.CreateFileW.restype = ctypes.c_void_p
        kernel.CloseHandle.argtypes = [ctypes.c_void_p]
        locked = release / "nested" / "runtime.dll"
        handle = kernel.CreateFileW(str(locked), 0x80000000, 0, None, 3, 0x80, None)
        assert handle != ctypes.c_void_p(-1).value
        try:
            try:
                build.require_unlocked_release(release)
            except build.BuildBlocked as error:
                assert "tray icon" in str(error) and "Closing its window only hides it" in str(error)
            else:
                raise AssertionError("Locked nested DLL was accepted")
            checks.append("A real exclusive Windows DLL lock is detected with tray Exit instructions")
            (root / "PythonMonitor.csproj").write_text("test fixture; never published")
            with patch.object(build, "__file__", str(root / source.name)), patch.object(build.shutil, "which", return_value="dotnet"), patch.object(build.subprocess, "run") as publish, patch.object(sys, "argv", [str(source), "--no-pause"]), contextlib.redirect_stdout(io.StringIO()):
                try:
                    build.main()
                except build.BuildBlocked:
                    pass
                else:
                    raise AssertionError("Build proceeded with a locked release")
                publish.assert_not_called()
            checks.append("Lock preflight blocks publishing before any subprocess is started")
            shutil.copy2(source, root / source.name)
            launcher = "import runpy,sys; from unittest.mock import patch; sys.argv=[sys.argv[1], '--no-pause']; lock=patch('shutil.which', return_value='dotnet'); lock.start(); runpy.run_path(sys.argv[0],run_name='__main__')"
            result = subprocess.run([sys.executable, "-c", launcher, str(root / source.name)], cwd=root, capture_output=True, text=True, timeout=15)
            assert result.returncode == 1
            assert "BUILD BLOCKED" in result.stderr and "Traceback" not in result.stderr
            assert "Building XA Python Monitor" not in result.stdout
            assert not list(root.glob("crash_log_*.log"))
            checks.append("CLI returns failure with a clear message and no retry flood or crash traceback for expected locks")
        finally:
            kernel.CloseHandle(handle)
        assert all(path.read_bytes() == data for path, data in files.items())
        build.require_unlocked_release(release)
        checks.append("Blocked builds preserve release contents and release preflight handles")
        with patch.object(build, "__file__", str(root / source.name)), patch.object(build.shutil, "which", return_value="dotnet"), patch.object(build.subprocess, "run") as publish, patch.object(sys, "argv", [str(source), "--no-pause"]), contextlib.redirect_stdout(io.StringIO()):
            assert build.main() == 0
            publish.assert_called_once_with(["dotnet", "publish", "PythonMonitor.csproj", "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", "release"], cwd=root, check=True)
        checks.append("Unlocked builds retain the original project-relative publish arguments")
        receipt = release / "self-test-results.json"
        for exit_code, results in [(0, []), (9, ["PASS: fixture"])]:
            def simulate_run(command, **kwargs):
                if "--self-test" in command:
                    receipt.write_text(json.dumps({"passed": True, "results": results}))
                    return subprocess.CompletedProcess(command, exit_code)
                return subprocess.CompletedProcess(command, 0)

            output = io.StringIO()
            with contextlib.ExitStack() as stack:
                stack.enter_context(patch.object(build, "__file__", str(root / source.name)))
                stack.enter_context(patch.object(build.shutil, "which", return_value="dotnet"))
                stack.enter_context(patch.object(build.subprocess, "run", side_effect=simulate_run))
                stack.enter_context(patch.dict(os.environ, {"PYTHON_MONITOR_TEST_PYTHON": sys.executable}))
                stack.enter_context(patch.object(sys, "argv", [str(source), "--test", "--no-pause"]))
                stack.enter_context(contextlib.redirect_stdout(output))
                try:
                    build.main()
                except subprocess.CalledProcessError as error:
                    assert exit_code != 0 and error.returncode == exit_code
                except RuntimeError:
                    assert exit_code == 0 and not results
                else:
                    raise AssertionError("Unconfirmed test success was accepted")
            assert not receipt.exists() and "BUILD SUCCESSFUL" not in output.getvalue()
            assert "\x1b" not in output.getvalue()
        checks.append("Empty suites and failed test processes cannot leave a success receipt or announce a passing build")
    return {"passed": True, "checks": checks}


if __name__ == "__main__":
    print(json.dumps(run(), indent=2))
