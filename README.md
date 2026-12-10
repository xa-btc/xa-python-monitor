# XA Python Monitor

XA Python Monitor is a Windows desktop app for running Python scripts unattended while you’re signed in. Each script has its own interpreter, arguments, working directory, startup order and recovery policy. The dashboard shows which scripts are running and what they last printed.

![XA Python Monitor dashboard showing example script profiles and live output](docs/screenshots/dashboard.png)

[Project on GitHub](https://github.com/xa-btc/xa-python-monitor) · [XA Docs](https://xadocs.com/apps/xa-python-monitor/)

## Build and run

Use Windows x64, Python 3.8 or newer and a .NET SDK with Windows desktop support that targets .NET 8. The first build restores the runtime packs from NuGet. The self-contained build uses .NET 8.0.33 to match the server release. To rebuild an existing installation, first exit XA Python Monitor from its tray menu when your scripts can safely stop.

```powershell
python "1. Build.py" --no-pause
.\release\PythonMonitor.exe
```

## Monitor a script

1. Select **Add script**, choose the Python executable and script, then set the working directory and any arguments. Stop any other launcher for that script before pressing the row’s play button.
2. Use **↻** to select scripts for **Start enabled**. The row arrows set their launch order. Selected scripts also start when the app opens if automatic startup is enabled in **Settings**.
3. Select a row to read its stdout and stderr, choose **Show all running** for combined output, or use **↗** to open a separate viewer. For a script that prints regularly, set **Progress text** to a message that signals successful work so missed progress can raise an incident.

[View the compact dashboard](docs/screenshots/compact.png) · [View a script’s output window](docs/screenshots/script-output.png)

Closing the dashboard keeps scripts running in the tray. **Stop**, **Stop all** and tray **Exit** request cooperative shutdown and wait up to 60 seconds by default. If a script stays running, the UI asks before forcing it to stop. Automatic recovery defaults to retrying unexpected exits and restarting a script after two hours without qualifying activity, with up to three attempts per rolling hour. Review those defaults for scripts that stay quiet or need time to finish writes. [Shutdown behavior](docs/SHUTDOWN.md)

Profiles, logs and incident reports are stored under `%LOCALAPPDATA%\Python Monitor`. Optional Discord notifications send incident summaries to your configured webhook. Including recent output requires opting in. To query the open dashboard from the same Windows session, run `python tools/monitor_api.py status`. The local API binds to loopback and requires a per-launch token. [Local API reference](docs/API.md)

## Verify a build

Set the test interpreter and run the following from the project directory. The launcher publishes the app and runs its self-tests with disposable scripts. The two Python checks exercise release locks and staged-update behavior in temporary directories.

```powershell
$env:PYTHON_MONITOR_TEST_PYTHON = (Get-Command python -CommandType Application).Source
python "1. Build.py" --test --no-pause
python tools/test_build_launcher.py
python tools/test_api_package.py
```

The separate `2. Update and Run.py` launcher installs a previously prepared runtime package from local staging. Use the build command above for a source checkout.

## License

XA Python Monitor is licensed under the GNU Affero General Public License, version 3 or later. [Full license](LICENSE)
