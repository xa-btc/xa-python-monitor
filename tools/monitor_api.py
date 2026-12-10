"""Authenticated local client for XA Python Monitor. Uses only Python's standard library."""

import argparse
import csv
import ctypes
import io
import json
import os
from pathlib import Path
import sys
import subprocess
import urllib.error
import urllib.parse
import urllib.request


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def default_connection():
    session = ctypes.c_ulong()
    if os.name != "nt" or not ctypes.windll.kernel32.ProcessIdToSessionId(os.getpid(), ctypes.byref(session)):
        raise ValueError("Pass --connection with this monitor's private connection file.")
    return Path(__file__).resolve().parents[1] / "xapr" / "control-api" / f"session-{session.value}.json"


def load_connection(path):
    connection = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    url = urllib.parse.urlsplit(connection["baseUrl"])
    if (connection.get("schemaVersion") != 1 or url.scheme != "http" or url.hostname != "127.0.0.1"
            or not url.port or url.username or url.password or url.path or url.query or url.fragment):
        raise ValueError("The connection file must identify a local XA Python Monitor API.")
    token = connection.get("token", "")
    if not isinstance(token, str) or len(token) != 64 or any(value not in "0123456789abcdefABCDEF" for value in token):
        raise ValueError("The connection file contains an invalid API token.")
    return connection


def authorize_client():
    """Register this local Windows account to read future API connection files."""
    result = subprocess.run(["whoami.exe", "/user", "/fo", "csv", "/nh"], check=True, capture_output=True, text=True)
    sid = next(csv.reader(io.StringIO(result.stdout)))[-1].strip()
    if not sid.startswith("S-1-5-21-") or not all(value.isdigit() for value in sid.split("-")[4:]):
        raise ValueError("Could not identify this local Windows account SID.")
    path = Path(__file__).resolve().parents[1] / "xapr" / "api-client-sids.json"
    registration = json.loads(path.read_text(encoding="utf-8-sig")) if path.exists() else {"clientSids": []}
    identities = registration["clientSids"]
    if not isinstance(identities, list) or not all(isinstance(identity, str) for identity in identities):
        raise ValueError("Invalid existing API client registration.")
    if sid not in identities:
        if len(identities) >= 8:
            raise ValueError("At most eight local API clients may be registered.")
        identities.append(sid)
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_suffix(".json.tmp")
        temporary.write_text(json.dumps(registration, indent=2) + "\n", encoding="utf-8")
        os.replace(temporary, path)
    print(f"Registered local client {sid}. Restart the monitor to apply this access.")
    return 0


def request(connection, method, route, body=None):
    data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
    if data is not None and len(data) > 65536:
        raise ValueError("Profile JSON is limited to 64 KiB.")
    headers = {"Authorization": "Bearer " + connection["token"], "Accept": "application/json"}
    if data is not None:
        headers["Content-Type"] = "application/json"
    message = urllib.request.Request(connection["baseUrl"] + "/api/v1/" + route, data=data, headers=headers, method=method)
    # Local control never uses an environment proxy, follows a redirect, or retries a mutation.
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())
    try:
        with opener.open(message, timeout=12) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        try:
            detail = json.load(error)["error"]["message"]
        except (ValueError, KeyError, TypeError):
            detail = "The API rejected the request."
        raise ValueError(f"HTTP {error.code}: {detail}") from None


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--connection", type=Path, help="Private API connection JSON (auto-detected in the project by default)")
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("authorize-client", help="Allow this Windows account to read connection files after the monitor restarts")
    for name in ("status", "profiles", "recovery", "options", "output-running", "start-enabled", "start-all", "start-selected", "cancel-startup"):
        commands.add_parser(name)
    for name in ("get", "remove", "start", "output", "stop"):
        command = commands.add_parser(name)
        command.add_argument("id")
        if name == "stop":
            command.add_argument("--confirm", action="store_true", required=True, help="Acknowledge forced termination of this worker")
    for name in ("add", "update", "set-health", "set-recovery", "set-options"):
        command = commands.add_parser(name)
        if name in ("update", "set-health"):
            command.add_argument("id")
        command.add_argument("file", type=Path, help="UTF-8 JSON file containing fields to set")
    command = commands.add_parser("move")
    command.add_argument("id")
    command.add_argument("direction", choices=("up", "down"))
    command = commands.add_parser("auto-start", help="Select or deselect automatic launch on the next app startup; does not launch now")
    command.add_argument("id")
    command.add_argument("enabled", choices=("on", "off"))
    command = commands.add_parser("stop-all")
    command.add_argument("--confirm", action="store_true", required=True, help="Acknowledge forced termination of all monitored workers")
    args = parser.parse_args(argv)
    try:
        if args.command == "authorize-client":
            return authorize_client()
        connection_path = args.connection or default_connection()
        connection = load_connection(connection_path)
        body = None
        if hasattr(args, "file"):
            if args.file.stat().st_size > 65536:
                raise ValueError("Profile JSON is limited to 64 KiB.")
            body = json.loads(args.file.read_text(encoding="utf-8-sig"))
            if not isinstance(body, dict):
                raise ValueError("Send a JSON object containing fields to set.")
        profile_route = "profiles/" + urllib.parse.quote(args.id, safe="") if hasattr(args, "id") else ""
        method, route = {
            "status": ("GET", "status"), "profiles": ("GET", "profiles"), "recovery": ("GET", "recovery"),
            "options": ("GET", "options"), "set-options": ("PUT", "options"),
            "output-running": ("GET", "output/running"),
            "auto-start": ("PUT", profile_route + "/auto-start"),
            "get": ("GET", profile_route), "remove": ("DELETE", profile_route),
            "add": ("POST", "profiles"), "update": ("PUT", profile_route), "set-recovery": ("PUT", "recovery"),
            "set-health": ("PUT", profile_route + "/health"),
            "start": ("POST", profile_route + "/start"), "stop": ("POST", profile_route + "/stop"),
            "output": ("GET", profile_route + "/output"), "move": ("POST", profile_route + "/move"),
            "start-enabled": ("POST", "startup/enabled"), "start-all": ("POST", "startup/enabled"), "cancel-startup": ("POST", "startup/cancel"),
            "start-selected": ("POST", "startup/auto"),
            "stop-all": ("POST", "stop-all"),
        }[args.command]
        if args.command in ("stop", "stop-all"):
            body = {"confirm": True}
        elif args.command == "move":
            body = {"direction": args.direction}
        elif args.command == "auto-start":
            body = {"enabled": args.enabled == "on"}
        print(json.dumps(request(connection, method, route, body), indent=2, ensure_ascii=False))
        return 0
    except FileNotFoundError as error:
        print(f"File not found: {error.filename}. Start the API-enabled release; its Local API button shows the connection file.", file=sys.stderr)
    except urllib.error.URLError:
        print("Cannot reach the monitor. Check that the updated app is running in this Windows session; inspect status before retrying a change.", file=sys.stderr)
    except (ValueError, OSError, KeyError, TypeError) as error:
        print(str(error), file=sys.stderr)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
