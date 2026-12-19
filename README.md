# Timeular Tracker → Zoho Projects

This is a fork of [adn77/timeular](https://github.com/adn77/timeular). adn77's original README:

> I have been using a Timeular Tracker Bluetooth Low Energy device from when it first came out a couple of years ago.
> Unfortunatly a paid subscription is now required to use the device (which I only discovered when I wanted to gift one of my trackers to my brother).
> This code frees your tracker of the need to have a timeular.com account and paid subscription.
>
> Don't expect a fancy frontend, the app is a Windows CLI application that searches for the first Timeular device it can connect to. It then subscribes to the
> "orientation changed" event and triggers an action.

The upstream project logged to [Kimai](https://www.kimai.org). **This fork logs time to Zoho Projects instead.** Each side of the die maps to a Zoho task. Flip the die and the time lands on that task.

The Bluetooth LE discovery, connection and orientation decoding in `Program.cs` are the upstream code, unchanged. All backend logic sits behind the `ITimeTracker` interface in `TimeTracker.cs`.

| File | Purpose |
|---|---|
| `Program.cs` | BLE device handling (upstream), toasts, start/stop scripts, config loading |
| `TimeTracker.cs` | `ITimeTracker` and `ZohoTimeTracker`: side → task mapping, the *timelog* and *timer* modes, state and crash recovery |
| `ZohoClient.cs` | Zoho Projects REST V3 calls and the retry policy |
| `ZohoAuth.cs` | OAuth2 refresh-token → access-token exchange with in-memory caching |
| `Log.cs` | Timestamped logging to the console and `Documents\timeular.log`, with secrets redacted |
| `timeular.sample.json` | Config template, copied to `Documents\timeular.json` on first run |

---

## 1. Register a Zoho OAuth client (one time)

The app uses a long-lived **refresh token**, which you generate once by hand. From it, the app fetches short-lived (~1 h) access tokens by itself.

1. Open the Zoho API Console for your data center: <https://api-console.zoho.com> (EU: `api-console.zoho.eu`, IN: `.in`, AU: `.com.au`, JP: `.jp`).
2. Click **Add Client** (or **Get Started**), choose **Self Client** and click **Create**.
3. Open the **Client Secret** tab and note the **Client ID** and **Client Secret**.

### Scopes

Request these scopes (comma-separated, no spaces):

```
ZohoProjects.timesheets.ALL,ZohoProjects.tasks.READ,ZohoProjects.portals.READ,ZohoProjects.projects.READ,ZohoProjects.users.READ
```

| Scope | Used for |
|---|---|
| `ZohoProjects.timesheets.ALL` | Adding time logs, and starting, stopping, reading and deleting timers. Each timesheet endpoint needs CREATE, READ or DELETE; `.ALL` covers all of them. |
| `ZohoProjects.tasks.READ` | Checking at startup that every configured side points to a real task, and showing its name |
| `ZohoProjects.portals.READ`, `ZohoProjects.projects.READ`, `ZohoProjects.users.READ` | Only for looking up your portal, project and user IDs (step 3). The app runs without them. |

> If a call fails with `INVALID_OAUTHSCOPE`, generate a new code with `ZohoProjects.tasks.ALL` instead of `.READ`. The `.READ` variant is not yet confirmed; see "Needs verification".

## 2. Generate the refresh token (one time)

1. In the Self Client, open **Generate Code** and paste the scopes above.
2. Choose a time duration (for example 10 minutes), enter any description, and click **Create**. If Zoho asks for a portal, pick your Zoho Projects portal.
3. Copy the code. Within its lifetime, exchange it for a refresh token.

**PowerShell (Windows):**

```powershell
$body = @{
  grant_type    = "authorization_code"
  client_id     = "YOUR_CLIENT_ID"
  client_secret = "YOUR_CLIENT_SECRET"
  code          = "THE_CODE_FROM_STEP_3"
}
Invoke-RestMethod -Method Post -Uri "https://accounts.zoho.com/oauth/v2/token" -Body $body
```

**curl (macOS/Linux):**

```bash
curl -s -X POST https://accounts.zoho.com/oauth/v2/token \
  --data-urlencode grant_type=authorization_code \
  --data-urlencode client_id=YOUR_CLIENT_ID \
  --data-urlencode client_secret=YOUR_CLIENT_SECRET \
  --data-urlencode code=THE_CODE_FROM_STEP_3
```

The response contains `refresh_token`. Store it **only** in `Documents\timeular.json`.

An `{"error":"invalid_code"}` response means the code expired or was already used. Generate a new code and try again.

Zoho rate-limits token refreshes (roughly 10 per 10 minutes per refresh token). The app caches the access token, so in normal use this never matters. Don't restart it in a tight loop.

## 3. Find your portal, user, project and task IDs

All IDs are numeric strings, like `1234567000000012345`. Put them in the config **as strings**, in quotes.

Replace the token below with a temporary access token, or with the `access_token` from the response in step 2.

```powershell
$h = @{ Authorization = "Zoho-oauthtoken YOUR_ACCESS_TOKEN" }
# portals -> use "id"
Invoke-RestMethod -Headers $h https://projectsapi.zoho.com/api/v3/portals
# portal users -> find your email, use its "id" as owner_zpuid
(Invoke-RestMethod -Headers $h https://projectsapi.zoho.com/api/v3/portal/PORTAL_ID/users).users | Select-Object id, email
# projects in a portal -> use "id"
Invoke-RestMethod -Headers $h https://projectsapi.zoho.com/api/v3/portal/PORTAL_ID/projects
# tasks in a project -> use "id"
Invoke-RestMethod -Headers $h https://projectsapi.zoho.com/api/v3/portal/PORTAL_ID/projects/PROJECT_ID/tasks
```

If you have [zoho-cli](https://github.com/flyingbits/zoho-cli), you can use `zoho projects users list --portal PORTAL_ID`, `zoho projects core list --portal PORTAL_ID` and `zoho projects tasks list --portal PORTAL_ID --project PROJECT_ID` instead.

> **Why `owner_zpuid` is required:** in live testing, Zoho rejected a time log without `owner_zpuid` with `HTTP 500 OPERATIONAL_VALIDATION_ERROR`. The identical request with it succeeded. This happened at least on a task with no assignee.

## 4. Configure

On first start, `timeular.sample.json` is copied to your **Documents** folder as `timeular.json`, and the app exits. Edit that file. The app refuses to start while it still contains `YOUR_…` placeholders, and prints which field is wrong.

| Key | Default | Meaning |
|---|---|---|
| `client_id`, `client_secret`, `refresh_token` | – | From steps 1 and 2. **Secret: never commit them.** |
| `accounts_url` | `https://accounts.zoho.com` | Zoho Accounts for your data center (`accounts.zoho.eu`, `.in`, `.com.au`, `.jp`, …) |
| `projects_api_url` | `https://projectsapi.zoho.com/api/v3` | Projects API for your data center (`projectsapi.zoho.eu`, …) |
| `portal_id` | – | Numeric portal ID from step 3 |
| `owner_zpuid` | – | Your Zoho Projects user ID (zpuid) from step 3. Time logs are recorded for this user. |
| `tracking_mode` | `timelog` | `timelog` or `timer`; see below |
| `bill_status` | `Billable` | `Billable` or `Non Billable` |
| `min_duration_seconds` | `60` | Shorter sessions are dropped. In timer mode the timer is deleted. Like upstream's "delete entries under 60 s". |
| `max_duration_hours` | `8` | A single session longer than this is cut off, with a toast (timelog mode). For when you forget the die. `0` disables the cap. |
| `sides` | – | Array of 9 entries. Index **0 is the base (resting) position and must be `null`**. Indexes 1–8 are die sides: `{ "label", "project_id", "task_id" }`, plus an optional `portal_id` that overrides the global one. Use `null` or empty IDs for unused sides. |
| `start_script`, `stop_script` | – | Optional scripts in Documents. They run on start and stop of tracking; the start script receives `PROJECT_ID.TASK_ID` as its first argument. |

Any orientation other than 1–8 (the upstream code treats 0 and 9 that way) means *resting in the base*, and tracking stops.

### Tracking modes

**`timelog` (default, recommended)**
- When a side comes up, the app records the start time locally, in `Documents\timeular.state.json`.
- When you flip away, to another side, an unmapped side or the base, it posts **one finished time log** to the previous side's task. The log carries the duration, the date and a note like `Timeular 09:05-10:17`.
- Nothing runs on the Zoho side, so a crash or Bluetooth drop never leaves a timer running.
- Sessions that cross midnight are split into one log per day.
- **Crash or restart recovery.** The state file is refreshed every 60 s.
  - If the app restarts and the die still shows the same side, the session simply continues.
  - If the die shows a different side, the old session is logged up to the last moment the app was known to be running, not up to "now".
- A time log that Zoho rejects, or that fails on the network, is **not retried**, because a retry could book the time twice. It is appended to `Documents\timeular-failed.log`, with the exact payload, so you can enter it by hand, and a toast tells you.

**`timer`**
- When a side comes up, the app starts a live Zoho timer on the task. When the side changes, it stops the timer, and Zoho then creates the time log.
- A timer that ran for less than `min_duration_seconds` is deleted instead.
- At startup, the app adopts a timer that is already running in Zoho on one of your mapped tasks, so it is stopped correctly on the next flip.
- Other running timers, on unmapped tasks, are never touched.

### Changes from upstream behavior
- Flipping to a side **without** a task now **stops** the previous session. Upstream left the previous Kimai timesheet running.
- The stop script runs before the start script when switching sides.
- Toast text is XML-escaped, so task names like `R&D` can't crash the toast.

## 5. Build on Windows

Requirements:
- Windows 10 (1703+) or 11 with Bluetooth LE.
- Visual Studio 2022 with the **.NET desktop development** workload.
- The **.NET Framework 4.8.1 Developer Pack / targeting pack**.

Steps:
1. Open `Timeular.sln`. Let NuGet restore `Newtonsoft.Json` and `Microsoft.Windows.SDK.Contracts`.
2. Select **Release | Any CPU** and build the **Timeular** project.
   - Command-line alternative: `msbuild Timeular.csproj /restore /p:Configuration=Release`.
3. The output is `bin\Release\Timeular.exe`, with `timeular.sample.json` next to it.
4. Run `Timeular.exe` once. It copies the sample config to `Documents\timeular.json` and exits. Fill it in (step 4) and run it again.

The project is classic .NET Framework, which means C# 7.3. Don't use newer language features in new code.

### Files the app writes (all in Documents)

| File | Content |
|---|---|
| `timeular.json` | Your config, including credentials |
| `timeular.state.json` | The currently open session (timelog mode) or running timer (timer mode). Deleted when nothing is tracked. |
| `timeular.log` (+ `.1`) | Detailed log, rotated at 5 MB. Tokens and secrets are redacted. |
| `timeular-failed.log` | Time logs Zoho did not accept, with their exact payload |

---

## 6. Hardware test checklist (Windows, with the tracker)

Keep `Documents\timeular.log` open while testing, for example with `Get-Content -Wait $HOME\Documents\timeular.log`. Check results in the Zoho Projects web UI under **Time Logs**. Use a scratch task where possible.

| # | Step | Expected |
|---|---|---|
| 1 | Build Release. Delete `Documents\timeular.json` and start the exe. | Build has no errors. The sample config is copied, "Please edit the config file" appears, and the app exits on a key press. |
| 2 | Start with the placeholder config unchanged. | The app refuses to start and names the offending field. |
| 3 | Set a wrong `refresh_token` and start. | The log shows `token refresh rejected by Zoho: invalid_code …` and a "Zoho login failed" toast appears. The BLE scan still starts ("Scanning ..."). |
| 4 | Use a valid config with sides 1 and 2 mapped and side 3 unmapped. Start the app with the die in its base. | The log lists `Side 1 -> <task name>` and `Side 2 -> …`, plus a warning for side 3. The tracker is found and connected, and the toast says "Not tracking. Flip your tracker to get started!" |
| 5 | Flip to side 1 and wait at least 2 minutes. | A "Currently Tracking <label> (<task name>)" toast appears, and `timeular.state.json` shows side 1. Nothing new appears in Zoho yet. |
| 6 | Flip to side 2. | In Zoho, **one** time log on side 1's task, today, with the right hours and the note `Timeular HH:mm-HH:mm`. The log shows `Logged 00:0x … (time log <id>)`, and the state file shows side 2. |
| 7 | Within 60 s, flip side 2 → side 1. | No time log for side 2; the log says `not logged`. |
| 8 | Flip to the unmapped side 3. | Side 1's session is logged, and a "No task assigned to side: 3" toast appears. The state file is gone. |
| 9 | Put the die back in the base. | A "Not tracking. Tracker is in its base." toast appears, and no extra log. |
| 10 | Flip to side 1, wait 2 minutes, then kill the process in Task Manager. Restart with the die on the same side. | The log says `Restored open segment … Device confirms side 1`. Flip to 2 later: **one** log covering the whole time since the original start. |
| 11 | Flip to side 1, wait 3 minutes, and kill the app. Flip to side 2 while it is down, wait 2 minutes, then restart. | Side 1 is logged only up to the last heartbeat, within about 1 minute of the kill, not up to the restart. |
| 12 | Unplug the network or disable Wi-Fi, then flip 1 → 2 after at least 1 minute. | An error toast appears, and `timeular-failed.log` contains the entry with its `log_object`. Reconnect and flip again: logging works. |
| 13 | While tracking, take the tracker out of BLE range or remove its battery, then bring it back. | It reconnects ("Connected: True"). No duplicate or extra time log. Tracking continues on the current side. |
| 14 | Set `"tracking_mode": "timer"`, restart, and flip to side 1. | A timer is running on the task in Zoho, and `timeular.state.json` has a `timer_id`. |
| 15 | Timer mode: after at least 2 minutes, flip to side 2. | Side 1's timer is stopped and a time log appears in Zoho. A new timer is running on side 2. |
| 16 | Timer mode: within 60 s, flip to the base. | Side 2's timer is deleted, with no time log. |
| 17 | Timer mode: flip to side 1, quit the app with any key, and restart. | The log says `Adopting running Zoho timer … on side 1`. The next flip stops it correctly. A timer you started manually on another task stays untouched. |
| 18 | Put `StartTracking.cmd` and `StopTracking.cmd` (for example `echo %* >> %USERPROFILE%\Documents\scripts.txt`) in Documents and switch sides. | The stop script runs, then the start script with `PROJECT_ID.TASK_ID`. |
| 19 | Use a tracker with battery at or below 40% (if available). | The battery warning toast still appears. |
| 20 | Name a mapped task with `&` or `<` in Zoho, then restart and flip to it. | The toast shows the name correctly, and nothing crashes. |
| 21 | Build the `Timeular_Packaging` (MSIX) project, if you use it. | The package builds and contains `timeular.sample.json`. |
| 22 | Leave the die on one side overnight (timelog mode). | The session is capped at `max_duration_hours` with a notice toast, and split at midnight. |

## 7. Needs verification on Windows/hardware

Everything below was written on macOS without a Windows machine or the tracker. **Verified on macOS:**
- All sources, including the unchanged BLE and toast code, compile with C# 7.3 against the real .NET Framework 4.8.1 reference assemblies and `Microsoft.Windows.SDK.Contracts` 10.0.26100.4948, with 0 warnings and 0 errors. This used a scratch SDK-style project, **not** the original `Timeular.csproj`/`Timeular.sln`.
- The Zoho logic (auth caching, 401/429/5xx handling, no retry on time-log POST, timelog and timer flows, crash recovery, midnight split, duration cap, failed-log file) passes an offline test suite against a simulated Zoho API.
- **The live Zoho API (`.com`) was checked from macOS on 2026-12-19, through this code** (`ZohoAuth`, `ZohoClient`, `ZohoTimeTracker` compiled for .NET 10):
  - Token refresh, and the `Zoho-oauthtoken` header against `projectsapi.zoho.com/api/v3`.
  - `GET /portals`, `/users`, `/projects`, and the task endpoint.
  - `GET /timelogs/timers` and its alias `/timesheet/timers`.
  - **A full timelog-mode cycle:** side 1 for 2 minutes, then base, posted one time log stored as `00:02` billable on the right task, date and user. It was read back, then deleted (204).

**Not verified. Please check on Windows:**
1. The original `Timeular.csproj` / `Timeular.sln` building under Visual Studio/MSBuild on Windows, including the ClickOnce settings (`ManifestKeyFile Timeular_TemporaryKey.pfx` is referenced but not in the repo; this is upstream and unchanged).
2. Anything involving the real device: BLE discovery, reconnect, orientation values, the battery read, and how toasts appear (checklist 4–13, 19).
3. The ordering of rapid flips. Flip events arrive on `async void` handlers; the tracker serialises them with a lock and stamps the flip time before any network call. Flip quickly between several sides and confirm the logs match.
4. **Timer mode against the live API.** Start, stop, delete and adopt were only tested against the simulated API, using payloads from the official docs. No real timer was started, so your own running timers were never touched. Run checklist 14–17 on a scratch task.
5. `ZohoProjects.tasks.READ` (and the other `.READ` lookups) as the minimum scopes. Live testing used an existing token with `.ALL` scopes, not a fresh Self Client with exactly the scopes listed above. Generate your token as in steps 1–2 and watch for `INVALID_OAUTHSCOPE` in the log.
6. Midnight split and the 8 h cap with real time (checklist 22).
7. The MSIX packaging project (checklist 21). The csproj now ships `timeular.sample.json` instead of `timeular.json`.
8. Logging time to a task that is assigned to *someone else*, or where your portal profile is not allowed to log time for yourself. Live testing used an unassigned task and an admin-level user.

## 8. Zoho API reference (as implemented)

**Sources:**
- The working [zoho-cli](https://github.com/flyingbits/zoho-cli) implementation, specifically `internal/auth/token.go`, `internal/http/client.go`, `internal/dc/dc.go`, `internal/projects/projects_timelogs.go`, and its integration tests.
- The official V3 docs at <https://projects.zoho.com/api-docs> (Time Logs → Timers, Bulk Time Logs).

| Call | Request | Status |
|---|---|---|
| Token refresh | `POST {accounts_url}/oauth/v2/token`, form fields `grant_type=refresh_token, client_id, client_secret, refresh_token` | live-verified |
| Auth header | `Authorization: Zoho-oauthtoken <access_token>` | live-verified |
| List portals | `GET {api}/portals` | live-verified |
| List portal users | `GET {api}/portal/{portal}/users` returns `{"users":[{"id": zpuid, "zuid", "email", …}]}` | live-verified |
| Get task | `GET {api}/portal/{portal}/projects/{project}/tasks/{task}` returns a task object with top-level `name` | live-verified |
| Add time log | `POST {api}/portal/{portal}/addbulktimelogs`, form field `log_object=[{"project_id","item_id","type":"task","date":"yyyy-MM-dd","hours":"HH:MM","bill_status","log_name","notes","owner_zpuid"}]`. Response `{"log_hours":{…},"time_logs":[{"log_details":[{"id",…}]}]}` | live-verified (`owner_zpuid` required, `"00:02"` stored as 2 min) |
| Get / delete time log | `GET {api}/portal/{portal}/projects/{project}/logs/{id}?type=task`; `DELETE` the same path with JSON `{"module":"task"}` returns 204 | live-verified (only the test harness uses these) |
| Running timers | `GET {api}/portal/{portal}/timelogs/timers` returns `{"timer":[{"id","task_id","created_date","type","time_spent",…}]}` | live-verified |
| Start timer | `POST {api}/portal/{portal}/timelogs/timers` with JSON `{"entity_id": task, "project_id", "module_name":"tasks"}`, response `{"id": timer}` | docs only |
| Stop timer | `PATCH {api}/portal/{portal}/timelogs/timers/{timer}/stop` with JSON `{"item_id","project_id","type":"task","bill_status","notes"}` (creates the time log) | docs only |
| Delete timer | `DELETE {api}/portal/{portal}/timelogs/timers/{timer}` | docs only |

`{api}` is `projects_api_url`, default `https://projectsapi.zoho.com/api/v3`.
