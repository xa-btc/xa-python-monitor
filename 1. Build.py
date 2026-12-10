############################################################################################################################
#
#  ██████╗ ███╗   ███╗    ██████╗ ██╗   ██╗██╗██╗     ██████╗
#  ██╔══██╗████╗ ████║    ██╔══██╗██║   ██║██║██║     ██╔══██╗
#  ██████╔╝██╔████╔██║    ██████╔╝██║   ██║██║██║     ██║  ██║
#  ██╔═══╝ ██║╚██╔╝██║    ██╔══██╗██║   ██║██║██║     ██║  ██║
#  ██║     ██║ ╚═╝ ██║    ██████╔╝╚██████╔╝██║███████╗██████╔╝
#  ╚═╝     ╚═╝     ╚═╝    ╚═════╝  ╚═════╝ ╚═╝╚══════╝╚═════╝
#
# Publish the self-contained Windows XA Python Monitor application.
#
# Runs the existing .NET Release publish workflow from this project's directory.
# Optionally runs the application's isolated self-tests using the configured test interpreter.
#
# Core Features:
# • Self-contained Windows x64 Release output in release/
# • Optional --test, with the existing -Test spelling also accepted
# • Project-relative paths regardless of the launch directory
# • Failure exit codes and timestamped crash reports
#
# Important Note: Exit XA Python Monitor from its tray before replacing its release files.
#
# XA Python Monitor Build v1.01
# Created by: XA Python Monitor project
# Last Updated: 2026-10-22
#
# ## Release Notes ##
# v1.01 - Refuse locked release files before publishing with a clear tray Exit instruction.
# v1.00 - Replace Build.ps1 with a Python build launcher.
#
############################################################################################################################

import argparse
import ctypes
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import traceback


class BuildBlocked(RuntimeError):
    """An expected preflight failure that needs no crash traceback."""


def message(text, color, stream=None):
    stream = sys.stdout if stream is None else stream
    if stream.isatty() and "NO_COLOR" not in os.environ:
        if os.name == "nt":
            import msvcrt
            handle = ctypes.c_void_p(msvcrt.get_osfhandle(stream.fileno()))
            mode = ctypes.c_ulong()
            kernel = ctypes.windll.kernel32
            if kernel.GetConsoleMode(handle, ctypes.byref(mode)):
                kernel.SetConsoleMode(handle, mode.value | 4)
        text = f"\033[{color}m{text}\033[0m"
    print(text, file=stream, flush=True)


def require_unlocked_release(release):
    """Check existing output without writing it or stopping any process."""
    if os.name != "nt" or not release.is_dir():
        return
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_void_p]
    kernel.CreateFileW.restype = ctypes.c_void_p
    kernel.CloseHandle.argtypes = [ctypes.c_void_p]
    for path in sorted(release.rglob("*")):
        if not path.is_file():
            continue
        handle = kernel.CreateFileW(str(path), 0xC0000000, 0, None, 3, 0x80, None)
        if handle == ctypes.c_void_p(-1).value:
            error = ctypes.get_last_error()
            if error in (32, 33):
                raise BuildBlocked(
                    f"A release file is still in use: {path.name}.\n"
                    "Right-click the XA Python Monitor tray icon and choose Exit. Closing its window only hides it.\n"
                    "Exit stops its owned scripts. Then rerun this build, or use 2. Update and Run.py for the validated update.\n"
                    "No publish was started and no release files were changed by this build."
                )
            raise BuildBlocked(f"Cannot access release file {path.name} for replacement (Windows error {error}). Run the build in the account that owns this installation.")
        kernel.CloseHandle(handle)


def main():
    parser = argparse.ArgumentParser(description="Publish XA Python Monitor for Windows x64.")
    parser.add_argument("--test", "-Test", action="store_true", help="Run isolated application self-tests after publishing.")
    parser.add_argument("--no-pause", action="store_true", help="Exit without waiting for Enter in an interactive console.")
    args = parser.parse_args()

    root = Path(__file__).resolve().parent
    dotnet = shutil.which("dotnet")
    if dotnet is None:
        raise RuntimeError("The .NET 8 SDK is required. Install it and make dotnet available on PATH.")
    if not (root / "PythonMonitor.csproj").is_file():
        raise FileNotFoundError("PythonMonitor.csproj must be beside this build script.")
    if args.test:
        interpreter = Path(os.environ.get("PYTHON_MONITOR_TEST_PYTHON", ""))
        if not interpreter.is_absolute() or not interpreter.is_file():
            raise RuntimeError("Set PYTHON_MONITOR_TEST_PYTHON to the full path of a test Python executable before using --test.")

    require_unlocked_release(root / "release")
    message("Building XA Python Monitor (Release, self-contained Windows x64)...", "94")
    subprocess.run(
        [dotnet, "publish", "PythonMonitor.csproj", "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", "release"],
        cwd=root,
        check=True,
    )
    if args.test:
        result_path = root / "release" / "self-test-results.json"
        result_path.unlink(missing_ok=True)
        message("Running isolated application self-tests...", "94")
        result = subprocess.run(
            [str(root / "release" / "PythonMonitor.exe"), "--self-test"],
            cwd=root,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
            check=False,
        )
        if not result_path.is_file():
            if result.returncode:
                raise subprocess.CalledProcessError(result.returncode, result.args)
            raise RuntimeError(f"Self-tests produced no result file (exit code {result.returncode}).")
        result_text = result_path.read_text(encoding="utf-8-sig")
        receipt = json.loads(result_text)
        results = receipt.get("results")
        completed = isinstance(results, list) and bool(results) and all(
            isinstance(line, str) and line.startswith("PASS: ") for line in results
        )
        if receipt.get("passed") is True and (result.returncode or not completed):
            result_path.unlink()
        else:
            print(result_text, flush=True)
        if result.returncode:
            raise subprocess.CalledProcessError(result.returncode, result.args)
        if receipt.get("passed") is not True or not completed:
            raise RuntimeError("The self-test receipt did not confirm any completed, passing suite.")
    message(f"BUILD SUCCESSFUL: {root / 'release' / 'PythonMonitor.exe'}", "92")
    return 0


if __name__ == "__main__":
    try:
        exit_code = main()
    except KeyboardInterrupt:
        message("\nBuild canceled.", "38;5;208", sys.stderr)
        exit_code = 130
    except BuildBlocked as error:
        message(f"BUILD BLOCKED: {error}", "91", sys.stderr)
        exit_code = 1
    except Exception as error:
        report = traceback.format_exc()
        message(report, "91", sys.stderr)
        crash_path = Path(__file__).resolve().parent / f"crash_log_{datetime.now():%Y-%m-%d_%H-%M-%S}.log"
        try:
            crash_path.write_text(report, encoding="utf-8")
            print(f"Build failure details: {crash_path}", file=sys.stderr)
        except OSError as log_error:
            print(f"Could not save build failure details: {log_error}", file=sys.stderr)
        print("For locked release files, exit XA Python Monitor using its tray menu and retry.", file=sys.stderr)
        exit_code = error.returncode if isinstance(error, subprocess.CalledProcessError) else 1
    if "--no-pause" not in sys.argv and sys.stdin is not None and sys.stdin.isatty() and sys.stdout.isatty():
        try:
            input("Press Enter to exit...")
        except (EOFError, KeyboardInterrupt):
            pass
    raise SystemExit(exit_code)
