# XA Python Monitor local API

The running desktop app owns the API and its state. Requests run through the WPF dispatcher and the same profile persistence and worker ownership used by the UI. Creating a profile never launches its script. Version 0.3.2 adds live health-only changes; version 0.3.1 introduced enabled-only bulk startup and combined output (older versions support their original routes); an already-running older build needs one restart. There is no remote server, public listener, firewall exception or startup registration with Windows. Saved ↻ selections can launch workers when the desktop app starts.

## Connect from Codex or a terminal

Build and launch the desktop app as described in the [README](../README.md). In the same Windows session, run the following commands from the project directory to check the connection and list saved profiles.

The app uses Kestrel with an explicit `IPAddress.Loopback` listener and a dynamically assigned port. Every route requires `Authorization: Bearer <token>`. The private connection file contains `baseUrl`, `token`, `instanceId`, `pid`, `sessionId` and `executable`. Do not print its token, commit it, or include it in reports. **Local API** in the dashboard shows the connection file's location. In this source project it is `xapr/control-api/session-<Windows-session-id>.json`; a standalone app without the project uses `%LOCALAPPDATA%/Python Monitor/xapr/control-api/` instead.

Connection-file ACLs allow the monitor's Windows account full access and explicitly registered client accounts read access. A separate Codex sandbox account can register itself with `python tools/monitor_api.py authorize-client`; the app applies `xapr/api-client-sids.json` on its next startup. Registration does not grant access to existing files until that restart. No broad Users or Everyone rule is added. Treat the registration file and connection file as private control configuration. A new API token is generated each launch, and orderly exit removes that instance's connection file.

```powershell
python tools/monitor_api.py status
python tools/monitor_api.py profiles
python tools/monitor_api.py --connection 'C:\path\to\session-2.json' status
```

The client accepts only a connection URL on `http://127.0.0.1`, ignores environment proxies, rejects redirects, and does not retry mutations. The server rejects browser `Origin`/`Sec-Fetch-*` requests and non-loopback Host values, requires authentication for reads as well as writes, limits JSON bodies to 64 KiB and disables response caching and HTTP request logging. CORS is not enabled. Binding to a concrete loopback IP follows [Microsoft's Kestrel endpoint guidance](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-8.0).

## Add and maintain a profile

Save a UTF-8 JSON object to a private file such as `xapr/new-profile.json`. Use actual absolute paths on this machine. The monitor validates paths without importing or running the script. Empty/omitted working directory defaults to the script's directory. Set useful readiness markers after reviewing the script; markers are not required for an individual start.

```json
{
  "name": "Example watcher",
  "python": "C:\\path\\to\\venv\\Scripts\\python.exe",
  "script": "C:\\path\\to\\watcher.py",
  "workingDirectory": "C:\\path\\to",
  "arguments": [],
  "startupReadyContains": ["Connected successfully"],
  "useGlobalRecovery": true
}
```

```powershell
python tools/monitor_api.py add xapr/new-profile.json
python tools/monitor_api.py get PROFILE_ID
python tools/monitor_api.py update PROFILE_ID xapr/profile-changes.json
python tools/monitor_api.py move PROFILE_ID up
python tools/monitor_api.py remove PROFILE_ID
```

Profile responses contain `profile`, `priority`, `snapshot`, `canStart`, `canStop`, `effectiveRecovery` and `redactValueCount`. Copy the server-assigned `profile.id` for subsequent calls. The API never accepts a caller-assigned ID. Input names use camelCase and match Profile fields; unknown, duplicate and null fields are rejected. PUT applies supplied fields to the existing profile, so omitted fields and redaction secrets survive. GET omits `redactValues` and never returns the Discord secret. Arguments and paths are private configuration and may themselves contain sensitive information. Global recovery PUT also preserves omitted values.

Editing/removing a profile requires it to have no owned process or pending recovery. The same script path cannot appear in another profile. Profile changes and reordering require an inactive startup sequence. Failed persistence leaves the live profile/order unchanged. Remove retains incident reports and logs.

## Worker commands

```powershell
python tools/monitor_api.py start PROFILE_ID
python tools/monitor_api.py output PROFILE_ID
python tools/monitor_api.py stop PROFILE_ID --confirm
python tools/monitor_api.py start-enabled
python tools/monitor_api.py output-running
python tools/monitor_api.py cancel-startup
python tools/monitor_api.py stop-all --confirm
python tools/monitor_api.py recovery
python tools/monitor_api.py set-recovery xapr/recovery-changes.json
```

Start enabled uses saved table order and the configured initial delay/gap, launching only profiles with autoStart=true. The legacy start-all and start-selected client commands and /startup/start and /startup/auto routes are aliases with the same enabled-only behavior. POST /startup/ready provides advanced strict stdout readiness for enabled profiles, using the configured stability interval; no unselected profile is launched by either mode. Cancel leaves running workers alone. Stop commands cancel queued startup and forced recovery as before.

Concurrent UI dialogs/actions block API mutation with HTTP 409. The API returns immediately after accepting a start/stop; inspect `snapshot`, `runningCount` and `stoppableCount` until cleanup completes. It never adopts existing external scripts or kills Python processes by executable name. API calls cannot edit Discord credentials or the notification queue. Recent output is the existing bounded, redacted tail; output and a PID do not prove useful work.

## Routes

All routes are relative to `/api/v1`. Success is HTTP 200 with JSON. Error bodies are `{"error":{"code":"...","message":"..."}}`.

| Method | Route | Body or result |
|---|---|---|
| GET | `/status` | Process/version, profile and worker counts, startup state and current issue |
| GET | `/profiles` | Ordered `profiles` array |
| GET | `/output/running` | Combined redacted recent output and runningCount; lines labeled by script |
| POST | `/profiles` | New profile fields; returns a stopped profile |
| GET | `/profiles/{id}` | Current profile and snapshot |
| PUT | `/profiles/{id}` | Partial profile fields; ID is immutable |
| PUT | `/profiles/{id}/health` | Partial whitelisted health rules, including for running workers; keeps the owned process |
| PUT | `/profiles/{id}/auto-start` | `{"enabled":true}` or `{"enabled":false}`; saves selection without launching, including for a running worker |
| DELETE | `/profiles/{id}` | Remove a stopped profile, retain evidence |
| GET | `/profiles/{id}/output` | Redacted recent `output` string |
| POST | `/profiles/{id}/start` | Explicit individual start |
| POST | `/profiles/{id}/stop` | `{"confirm":true}` |
| POST | `/profiles/{id}/move` | `{"direction":"up"}` or `{"direction":"down"}` |
| POST | `/startup/start` | Enabled-only timed startup (legacy route alias) |
| POST | `/startup/enabled` | Start enabled profiles with the saved delay |
| POST | `/startup/ready` | Advanced readiness-gated startup of enabled profiles |
| POST | `/startup/auto` | Explicitly start only selected profiles with configured initial delay/gap |
| POST | `/startup/cancel` | Cancel remaining starts |
| POST | `/stop-all` | `{"confirm":true}` |
| GET | `/recovery` | Global recovery policy |
| PUT | `/recovery` | Partial global recovery fields |
| GET | `/options` | Program timing, reporting and retry settings; no credentials |
| PUT | `/options` | Partial validated program settings; omitted values preserved |

HTTP 400 indicates invalid JSON/profile/fields or missing stop confirmation; 401 invalid/missing token; 403 unsupported host/browser client; 404 unknown profile/route; 409 running profile, duplicate script, active startup or busy UI; 413 oversized body; 415 non-JSON body; 429 concurrency limit; 503 storage failure, request deadline or shutdown. An unexpected failure returns 500 without exception details. After a timeout or disconnected response, inspect state before retrying a mutation: a request already executing on the UI thread may have committed. API startup failure is shown in the dashboard while ordinary monitoring remains available.

## Isolated verification

```powershell
$env:PYTHON_MONITOR_TEST_PYTHON = (Get-Command python -CommandType Application).Source
$process = Start-Process .\release\PythonMonitor.exe -ArgumentList '--preview','--api-test' -PassThru -Wait
$process.ExitCode
```

Inspect the process exit code and fresh `api-test-results.json` beside that executable. This mode uses temporary settings, an ephemeral local HTTP endpoint, synthetic Python workers and a subprocess running the shipped client. It does not read production settings or use Discord. Preview/UI and ordinary self-tests leave the API disabled. The full existing self-test suite additionally requires a working Windows-user DPAPI profile; record an environmental crypto failure separately from API results.

`python tools/test_api_package.py` checks installer lock detection, manifest integrity/path boundaries, interrupted-copy rollback, successful deployment/backups and client credential URL restrictions using disposable folders. It does not install into the real release or launch the dashboard.

## Version 0.3.0 timing and startup controls

`python tools/monitor_api.py options` reads program settings; `set-options xapr/options.json` partially updates them. `auto-start PROFILE_ID on` or `off` saves a startup flag without launching, including for a running script outside a sequence. `start-selected` explicitly begins the timed selected-only queue; it is a live launch command requiring user authorization. `autoStartEnabled` controls normal app startup, while this explicit command can still start the selections. New profile fields are `autoStart`, `monitorInactivity`, `errorIgnoreContains`, `transientErrorContains` and `errorRecoveryContains`.

## Version 0.3.1 enabled startup and combined logs

The bulk toolbar command is Start enabled. Unchecked scripts stay stopped through every bulk-start alias. The autoStart profile flag is shared by this manual command and application startup. GET /output/running (client output-running) merges up to 3000 lines from currently running profiles in capture order with script-name labels, preserving the per-worker redaction. Stopped profiles are excluded even if they still have retained output. The desktop view stores its pane ratio, double-height preference and Show all running choice in local Settings; those preferences do not change worker configuration.

## Version 0.3.2 health-only updates

Use `python tools/monitor_api.py set-health PROFILE_ID xapr/health-changes.json` to PUT a partial object to `/profiles/{id}/health`. Supported camelCase fields are monitorInactivity, silenceSeconds, startupGraceSeconds, progressContains, errorContains, errorIgnoreContains, transientErrorContains, errorRecoveryContains and errorGroupContains. Launch paths, arguments, startup selection, redaction secrets and recovery-policy fields are rejected on this route.

The update is persisted by the running app with a private exact settings backup. It preserves the owned process, PID, generation and elapsed/progress clocks, and rolls back health rules on storage failure. Every accepted call resets prior error/readiness classification and pending transient evidence; new output uses the new rules. Turning monitorInactivity off also cancels a pending inactivity replacement while leaving exit recovery intact. Active startup and open UI actions block this mutation. Full profile edits still require a stopped worker.

GET /status includes healthTuningStatus and appliedHealthTuningCount. Normal startup validates the local plan and applies it once before workers are created, recording the plan hash; previews/tests skip this production step. Error incidents now include optional Error evidence with the redacted causal line, timestamps, source and observation count. The existing Discord output opt-in controls whether that line is sent. GET/PUT /options expose repeatErrorAlertsEnabled (default false); enabled reminders require fresh matching errors rather than elapsed time alone.

## Version 0.3.4 shutdown state

GET /status adds shutdownActive. The UI's Stop/Stop all/tray Exit sequence blocks competing API mutations with HTTP 409 while requesting graceful shutdown and waiting for cleanup. GET status/output remain available. Options adds shutdownGraceSeconds (0 to 600; default 60) and shutdownForceWaitSeconds (1 to 120; default 10). Existing API stop/stop-all commands remain explicit forced operations requiring --confirm; they do not invoke modal graceful-shutdown dialogs. Use the UI for the staged cooperative shutdown workflow.
