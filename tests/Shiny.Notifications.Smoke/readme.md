# Shiny Notifications smoke test (Windows / Linux)

A console app that sends real notifications through Shiny and checks what the operating system did with them -
the part the `net11.0` unit tests (`tests/Shiny.Notifications.Tests`) can't reach.

| | Uses | Checked against |
|---|---|---|
| Windows | `Shiny.Notifications` (toasts, unpackaged app - the process name is the AUMID) | `ToastNotificationManager.History` |
| Linux | `Shiny.Notifications.Linux` (`org.freedesktop.Notifications` over D-Bus) | Shiny's delivered list; watch the bus with `dbus-monitor` (below) |

It covers: access and `GetAccessStatus`, sending (subtitle, payload, actions with a text reply, image, each channel
sound), `Silent`, `OnPresenting` / `OnReceived`, a `Hidden` presentation, `ExpiresAfter`, scheduled and repeating
notifications, and every `Cancel` scope. It prints `PASS` / `FAIL` per check and exits non-zero on a failure.

It needs a **signed-in desktop session** (toasts and the notification daemon live there), so it isn't in
`Build.slnf` or CI. Run it from that session:

```
cd tests/Shiny.Notifications.Smoke
dotnet run                      # Windows: add -p:MacOsTarget=   Linux: add -p:AndroidTarget= (no Android workload)
```

From a Mac with Parallels VMs (see `run-vm.sh` for what it assumes):

```
tests/Shiny.Notifications.Smoke/run-vm.sh windows
tests/Shiny.Notifications.Smoke/run-vm.sh linux
```

Notes:
- Linux checks schedules every 30 seconds, so the scheduled and repeating checks wait up to 45 seconds.
- GNOME Shell forwards each `Notify` internally - with
  `dbus-monitor --session "interface=org.freedesktop.Notifications"` every call shows twice; count the app's own sender.
- GNOME ignores `expire_timeout`; `ExpiresAfter` passing there proves Shiny closes the notification itself.
