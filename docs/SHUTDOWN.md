# Shutdown behavior

| Action | Result |
|---|---|
| Main window X or an ordinary WM_CLOSE/taskbar Close window request | Dashboard hides to the tray; workers keep running |
| Script output pop-out X | Viewer closes; the script keeps running |
| UI Stop, Stop all or tray Exit in version 0.3.4 | Confirm the request, ask scripts to shut down, wait for cleanup and final output, then separately ask before forcing any remaining script |
| Decline force after the grace expires | Monitor stays open and remaining scripts are not killed; an interrupt already delivered cannot be undone |
| Task Manager forced End task/End process, supervisor crash or forced host shutdown | App cleanup can be bypassed; Windows closes private jobs and terminates owned workers/descendants |
| API stop/stop-all with --confirm or automatic inactivity recovery | Existing explicit forced-stop behavior remains |

The app cannot promise that Task Manager forced termination is clean. Windows permits unconditional termination without giving the app an opportunity to prevent it, and the job lifetime policy intentionally stops owned descendants to prevent abandoned duplicate writers. See [Microsoft TerminateProcess](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-terminateprocess). Use normal UI shutdown when cleanup matters.

## Cooperative shutdown in version 0.3.4

Ordinary console Python interpreters launch in isolated hidden consoles with captured stdout/stderr and the same script arguments, environment and working directory. The monitor enables child CTRL+C inheritance. A short-lived helper checks the target's creation time and console membership through a current-user named pipe; the monitor verifies all console participants are in that worker's private job, except the known helper, before approving an interrupt. A shared console containing an unrelated process is refused. This follows [Microsoft's console-control signaling scope](https://learn.microsoft.com/en-us/windows/console/generateconsolectrlevent); no global signal is broadcast from the dashboard.

The interrupt gives Python a chance to handle KeyboardInterrupt and run finally/context-manager cleanup. Real safety still depends on the script's cleanup code and state handling; a signal alone cannot guarantee data integrity in every arbitrary script. GUI interpreters or a script that detaches from its console may not support this request. Unsupported or ignored requests leave the script running until it exits or the user explicitly approves force. A repeated shutdown request does not deliver a second interrupt into a cleanup block already in progress.

Settings exposes the initial cleanup wait, default 60 seconds, and the post-force termination/final-output wait, default 10 seconds. Zero for the initial wait skips waiting for script cleanup after attempting the request; it does not silently force. During shutdown the UI shows progress, pauses automatic recovery and blocks conflicting starts, profile/settings changes and API mutations. Output viewers and status reads remain available. An intentional interrupt/exit does not generate crash/error alerts or restart a manually stopped script. Final application cleanup runs only after owned workers have exited and output has drained. If cleanup still cannot finish, the monitor stays open for inspection.

Declining the first confirmation leaves workers running. Declining force after a request keeps the app alive to allow more time; already stopped scripts remain stopped and an already sent interrupt cannot be retracted. Window X continues to hide the dashboard, including during an ongoing requested shutdown; it does not cancel an already approved shutdown sequence.

## Upgrading older installations

Versions through 0.3.3 force-stop supervised workers on tray exit. Schedule the first upgrade when those scripts can safely stop. Cooperative shutdown becomes available after launching version 0.3.4.
