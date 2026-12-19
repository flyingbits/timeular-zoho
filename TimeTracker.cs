using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Timeular
{
    /// <summary>One die side mapped to a Zoho task (entry of the "sides" array in timeular.json).</summary>
    public class SideConfig
    {
        public string label;
        public string portal_id;   // optional, overrides the global portal_id
        public string project_id;
        public string task_id;

        public bool IsMapped
        {
            get { return !string.IsNullOrWhiteSpace(project_id) && !string.IsNullOrWhiteSpace(task_id); }
        }
    }

    public class ZohoTrackerOptions
    {
        public string ClientId;
        public string ClientSecret;
        public string RefreshToken;
        public string AccountsUrl = "https://accounts.zoho.com";
        public string ProjectsApiUrl = "https://projectsapi.zoho.com/api/v3";
        public string PortalId;
        /// <summary>Your Zoho Projects user id (zpuid); time logs are recorded for this user.</summary>
        public string OwnerZpuid;
        public string TrackingMode = ZohoTimeTracker.ModeTimelog;
        public string BillStatus = "Billable";
        public int MinDurationSeconds = 60;
        public double MaxDurationHours = 8;
        public SideConfig[] Sides = new SideConfig[0];
        /// <summary>Folder for timeular.state.json and timeular-failed.log (the user's Documents folder).</summary>
        public string DataDirectory;
    }

    public enum SideKind
    {
        /// <summary>Tracker resting in its base (any orientation other than 1..8): nothing is tracked.</summary>
        Base,
        /// <summary>Side 1..8 without a task in the config: nothing is tracked.</summary>
        Unmapped,
        /// <summary>Side 1..8 mapped to a Zoho task.</summary>
        Mapped
    }

    /// <summary>What happened on a side change, so the caller can run scripts and show toasts.</summary>
    public class SideChange
    {
        public SideKind Kind;
        /// <summary>True if a previously tracked side was closed (stop script should run).</summary>
        public bool StoppedPrevious;
        /// <summary>True if tracking of <see cref="Side"/> started (start script should run).</summary>
        public bool Started;
        public SideConfig Side;
    }

    /// <summary>
    /// Backend abstraction for the time tracking application. The BLE code only talks to this interface.
    /// </summary>
    public interface ITimeTracker
    {
        /// <summary>
        /// Restore/discover state and validate the configuration. Returns the side (1..8) that is
        /// currently being tracked, or 0 if none. Never throws for backend errors.
        /// </summary>
        Task<int> InitializeAsync();

        /// <summary>
        /// The tracker now shows <paramref name="side"/>; <paramref name="at"/> is the local time of the
        /// flip, captured before any awaiting. Calls are serialised in arrival order.
        /// </summary>
        Task<SideChange> OnSideChangedAsync(int side, DateTime at);

        /// <summary>The device reported the side we already believed active (e.g. after a reconnect).</summary>
        void ConfirmSide(int side);
    }

    /// <summary>
    /// Zoho Projects backend.
    ///
    /// tracking_mode "timelog" (default): the start of the current side is kept locally (and in
    /// timeular.state.json); when the side changes, a completed time log is POSTed to the previous
    /// side's task. Nothing runs in Zoho, so a crash or disconnect leaves no dangling timer.
    ///
    /// tracking_mode "timer": a Zoho timer is started on the task when its side comes up and stopped
    /// (which creates the time log in Zoho) when the side changes.
    /// </summary>
    public class ZohoTimeTracker : ITimeTracker, IDisposable
    {
        public const string ModeTimelog = "timelog";
        public const string ModeTimer = "timer";

        private const string StateFileName = "timeular.state.json";
        private const string FailedLogFileName = "timeular-failed.log";
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);

        private readonly ZohoTrackerOptions options;
        private readonly ZohoClient client;
        private readonly Action<string, string> notify;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private readonly object fileLock = new object();
        private readonly string stateFile;
        private readonly string failedLogFile;
        private readonly Dictionary<int, string> taskNames = new Dictionary<int, string>();
        private Timer heartbeat;

        private TrackerState state;
        // true between a restart that restored "state" and the first report from the device
        private bool restoredPending;

        /// <summary>Persisted between runs so time survives crashes/restarts.</summary>
        private class TrackerState
        {
            public string mode;
            public int side;
            public string label;
            public string portal_id;
            public string project_id;
            public string task_id;
            public DateTime start_utc;
            public DateTime last_seen_utc;
            public string timer_id;
            // true for a Zoho timer adopted at startup: its real start is unknown, so it is never discarded
            public bool start_unknown;
        }

        public ZohoTimeTracker(ZohoTrackerOptions options, ZohoClient client, Action<string, string> notify)
        {
            this.options = options;
            this.client = client;
            this.notify = notify ?? ((t, m) => { });
            stateFile = Path.Combine(options.DataDirectory, StateFileName);
            failedLogFile = Path.Combine(options.DataDirectory, FailedLogFileName);
        }

        /// <summary>Builds the HTTP client, OAuth helper and API client from the options.</summary>
        public static ZohoTimeTracker Create(ZohoTrackerOptions options, Action<string, string> notify)
        {
            HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Timeular-Zoho/1.0");
            ZohoAuth auth = new ZohoAuth(http, options.AccountsUrl, options.ClientId, options.ClientSecret, options.RefreshToken);
            ZohoClient client = new ZohoClient(http, auth, options.ProjectsApiUrl);
            return new ZohoTimeTracker(options, client, notify);
        }

        private bool TimerMode
        {
            get { return string.Equals(options.TrackingMode, ModeTimer, StringComparison.OrdinalIgnoreCase); }
        }

        private string Mode { get { return TimerMode ? ModeTimer : ModeTimelog; } }

        // ================================================================= startup

        public async Task<int> InitializeAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                Log.Info("Zoho tracker: mode=" + Mode + ", portal=" + options.PortalId + ", api=" + options.ProjectsApiUrl);
                state = LoadState();

                bool authOk = await ValidateSidesAsync().ConfigureAwait(false);

                if (state != null && state.mode != Mode)
                {
                    Log.Warn("State file was written in '" + state.mode + "' mode but tracking_mode is now '" + Mode + "'");
                    if (state.mode == ModeTimelog)
                    {
                        // keep the time: log the open segment up to the last moment we know it was running
                        restoredPending = true;
                        await CloseTimelogSegmentAsync(state.last_seen_utc.ToLocalTime()).ConfigureAwait(false);
                    }
                    else
                    {
                        notify("Timeular WARNING", "tracking_mode changed; a Zoho timer may still be running - please check Zoho");
                    }
                    SetState(null);
                }

                if (TimerMode)
                {
                    if (authOk) await AdoptRunningTimerAsync().ConfigureAwait(false);
                }
                else if (state != null)
                {
                    // crash/restart recovery: keep the segment open until the device tells us its side
                    restoredPending = true;
                    Log.Info("Restored open segment: side " + state.side + " (" + DescribeState(state) + ") since " +
                             state.start_utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) +
                             ", last seen " + state.last_seen_utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                }

                if (heartbeat == null)
                    heartbeat = new Timer(Heartbeat, null, HeartbeatInterval, HeartbeatInterval);

                if (state != null)
                    notify("Timeular", "Currently Tracking " + DescribeState(state));
                return state == null ? 0 : state.side;
            }
            catch (Exception e)
            {
                Log.Error("Zoho tracker initialisation failed", e);
                notify("Timeular ERROR", "Zoho initialisation failed - see timeular.log");
                return state == null ? 0 : state.side;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>Looks up every mapped task once so mistakes in the config show up at startup.</summary>
        private async Task<bool> ValidateSidesAsync()
        {
            int problems = 0;
            for (int side = 1; side <= 8; side++)
            {
                SideConfig cfg = SideFor(side);
                if (cfg == null)
                {
                    Log.Warn("Side " + side + ": no task assigned");
                    continue;
                }
                try
                {
                    JToken task = await client.GetTaskAsync(PortalFor(cfg), cfg.project_id, cfg.task_id).ConfigureAwait(false);
                    string name = ExtractTaskName(task);
                    if (name != null) taskNames[side] = name;
                    Log.Info("Side " + side + " -> " + (name ?? "(name not found in response)") +
                             " [portal " + PortalFor(cfg) + ", project " + cfg.project_id + ", task " + cfg.task_id + "]");
                }
                catch (ZohoAuthException e)
                {
                    notify("Timeular ERROR", "Zoho login failed: " + e.Message);
                    return false;
                }
                catch (ZohoApiException e)
                {
                    problems++;
                    Log.Warn("Side " + side + ": could not verify task " + cfg.task_id + " in project " + cfg.project_id + ": " + e.Message);
                }
            }
            if (problems > 0)
                notify("Timeular WARNING", problems + " side mapping(s) could not be verified - see timeular.log");
            return true;
        }

        internal static string ExtractTaskName(JToken task)
        {
            if (task == null || task.Type != JTokenType.Object) return null;
            JToken name = task["name"] ?? task.SelectToken("tasks[0].name") ?? task.SelectToken("task.name");
            return name == null ? null : name.ToString();
        }

        /// <summary>Timer mode: re-attach to a timer that is still running in Zoho (like Kimai's "active timesheet").</summary>
        private async Task AdoptRunningTimerAsync()
        {
            JToken response;
            try
            {
                response = await client.GetRunningTimersAsync(options.PortalId).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Warn("Could not read running Zoho timers: " + e.Message);
                return;
            }

            List<JToken> timers = TimersIn(response);
            Log.Info("Zoho reports " + timers.Count + " running timer(s)");

            if (state != null && state.timer_id != null)
            {
                if (timers.Any(t => IdOf(t) == state.timer_id))
                {
                    Log.Info("Adopting running timer " + state.timer_id + " for side " + state.side);
                    return;
                }
                Log.Info("Timer " + state.timer_id + " from the last run is no longer running (stopped in Zoho?)");
                SetState(null);
            }

            foreach (JToken timer in timers)
            {
                for (int side = 1; side <= 8; side++)
                {
                    SideConfig cfg = SideFor(side);
                    if (cfg != null && TimerRefersToTask(timer, cfg.task_id))
                    {
                        Log.Info("Adopting running Zoho timer " + IdOf(timer) + " on side " + side);
                        TrackerState adopted = NewState(side, cfg, DateTime.UtcNow, IdOf(timer));
                        DateTime created;
                        if (TryGetCreated(timer, out created))
                            adopted.start_utc = created;
                        else
                            adopted.start_unknown = true;
                        SetState(adopted);
                        return;
                    }
                }
            }
        }

        internal static List<JToken> TimersIn(JToken response)
        {
            JToken arr = response == null ? null
                : response.Type == JTokenType.Array ? response
                : response.Type == JTokenType.Object ? (response["timer"] ?? response["timers"]) : null;
            return arr != null && arr.Type == JTokenType.Array ? arr.Children().ToList() : new List<JToken>();
        }

        private static string IdOf(JToken timer)
        {
            JToken id = timer.Type == JTokenType.Object ? timer["id"] : null;
            return id == null ? null : id.ToString();
        }

        /// <summary>Running timers carry "created_date" as ISO-8601 UTC, e.g. "2026-12-19T19:32:51.154Z" (verified live).</summary>
        internal static bool TryGetCreated(JToken timer, out DateTime createdUtc)
        {
            createdUtc = DateTime.MinValue;
            JToken created = timer.Type == JTokenType.Object ? timer["created_date"] : null;
            if (created == null) return false;
            if (created.Type == JTokenType.Date)
            {
                createdUtc = ((DateTime)created).ToUniversalTime();
                return true;
            }
            DateTime parsed;
            if (DateTime.TryParse(created.ToString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out parsed))
            {
                createdUtc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Running timers name their task in "task_id" (verified live against /timelogs/timers). As a
        /// fallback, match the task id against any value in the timer object (ids are long unique numbers).
        /// </summary>
        internal static bool TimerRefersToTask(JToken timer, string taskId)
        {
            JToken direct = timer.Type == JTokenType.Object ? timer["task_id"] : null;
            if (direct != null) return direct.ToString() == taskId;
            JContainer container = timer as JContainer;
            IEnumerable<JToken> values = container != null ? container.DescendantsAndSelf() : new[] { timer };
            return values.OfType<JValue>().Any(v => v.Value != null && v.Value.ToString() == taskId);
        }

        // ============================================================ side changes

        public async Task<SideChange> OnSideChangedAsync(int side, DateTime at)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                SideConfig cfg = (side >= 1 && side <= 8) ? SideFor(side) : null;
                SideKind kind = (side >= 1 && side <= 8) ? (cfg != null ? SideKind.Mapped : SideKind.Unmapped) : SideKind.Base;
                SideChange result = new SideChange { Kind = kind, Side = cfg };
                Log.Info("Side changed to " + side + " (" + kind + ")" + (cfg != null ? " -> " + Describe(side, cfg) : ""));

                if (state != null && kind == SideKind.Mapped && state.side == side
                    && state.project_id == cfg.project_id && state.task_id == cfg.task_id)
                {
                    Log.Info("Already tracking side " + side + ", nothing to do");
                    restoredPending = false;
                    return result;
                }

                if (state != null)
                {
                    result.StoppedPrevious = true;
                    if (TimerMode)
                        await StopTimerAsync(at).ConfigureAwait(false);
                    else
                        // after a restart we only know the old side was up until our last heartbeat
                        await CloseTimelogSegmentAsync(restoredPending ? state.last_seen_utc.ToLocalTime() : at).ConfigureAwait(false);
                    SetState(null);
                }
                restoredPending = false;

                if (kind == SideKind.Unmapped)
                {
                    Log.Warn("Side " + side + " has no Zoho task assigned in timeular.json - not tracking");
                }
                else if (kind == SideKind.Mapped)
                {
                    if (TimerMode)
                        result.Started = await StartTimerAsync(side, cfg).ConfigureAwait(false);
                    else
                    {
                        SetState(NewState(side, cfg, at.ToUniversalTime(), null));
                        result.Started = true;
                    }
                    if (result.Started)
                        notify("Timeular", "Currently Tracking " + Describe(side, cfg));
                }
                return result;
            }
            finally
            {
                gate.Release();
            }
        }

        public void ConfirmSide(int side)
        {
            if (state != null && state.side == side && restoredPending)
            {
                Log.Info("Device confirms side " + side + ", continuing restored segment");
                restoredPending = false;
            }
        }

        // ============================================================ timelog mode

        private async Task CloseTimelogSegmentAsync(DateTime endLocal)
        {
            TrackerState s = state;
            DateTime startLocal = s.start_utc.ToLocalTime();
            TimeSpan duration = endLocal - startLocal;
            string what = DescribeState(s);

            if (duration.TotalSeconds < options.MinDurationSeconds)
            {
                Log.Info("Segment on " + what + " lasted " + (int)duration.TotalSeconds + " s (< " + options.MinDurationSeconds + " s), not logged");
                return;
            }
            if (options.MaxDurationHours > 0 && duration.TotalHours > options.MaxDurationHours)
            {
                TimeSpan cap = TimeSpan.FromHours(options.MaxDurationHours);
                Log.Warn("Segment on " + what + " lasted " + duration.TotalHours.ToString("0.0", CultureInfo.InvariantCulture) +
                         " h, capping at " + options.MaxDurationHours + " h (max_duration_hours)");
                notify("Timeular NOTICE", "Stopping previous activity after " + options.MaxDurationHours + "h");
                endLocal = startLocal + cap;
            }

            foreach (KeyValuePair<DateTime, DateTime> piece in SplitAtMidnight(startLocal, endLocal))
            {
                TimeLogEntry entry = new TimeLogEntry
                {
                    PortalId = s.portal_id,
                    ProjectId = s.project_id,
                    TaskId = s.task_id,
                    OwnerZpuid = options.OwnerZpuid,
                    Start = piece.Key,
                    End = piece.Value,
                    BillStatus = options.BillStatus,
                    LogName = "Timeular",
                    Notes = "Timeular " + piece.Key.ToString("HH:mm", CultureInfo.InvariantCulture) + "-" +
                            piece.Value.ToString("HH:mm", CultureInfo.InvariantCulture),
                };
                string hours = ZohoClient.FormatHours(entry.Duration);
                if (hours == "00:00") continue;
                try
                {
                    string id = await client.AddTaskTimeLogAsync(entry).ConfigureAwait(false);
                    Log.Info("Logged " + hours + " on " + entry.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
                             " to " + what + (id != null ? " (time log " + id + ")" : ""));
                }
                catch (Exception e)
                {
                    RecordFailedTimeLog(entry, e);
                    notify("Timeular ERROR", "Could not log " + hours + " to Zoho - saved to " + FailedLogFileName);
                }
            }
        }

        /// <summary>Splits [start, end) at local midnights so each Zoho time log stays within one day.</summary>
        internal static List<KeyValuePair<DateTime, DateTime>> SplitAtMidnight(DateTime start, DateTime end)
        {
            List<KeyValuePair<DateTime, DateTime>> pieces = new List<KeyValuePair<DateTime, DateTime>>();
            DateTime cursor = start;
            while (cursor.Date < end.Date)
            {
                DateTime midnight = cursor.Date.AddDays(1);
                pieces.Add(new KeyValuePair<DateTime, DateTime>(cursor, midnight));
                cursor = midnight;
            }
            if (end > cursor) pieces.Add(new KeyValuePair<DateTime, DateTime>(cursor, end));
            return pieces;
        }

        /// <summary>Appends a failed time log so no time is lost; it can be entered in Zoho by hand.</summary>
        private void RecordFailedTimeLog(TimeLogEntry entry, Exception e)
        {
            string readable = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) +
                " FAILED " + ZohoClient.FormatHours(entry.Duration) + " on " + entry.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
                " (" + entry.Notes + ") portal " + entry.PortalId + " project " + entry.ProjectId + " task " + entry.TaskId +
                ": " + e.Message;
            string json = "  log_object: " + new JArray(ZohoClient.BuildLogObject(entry)).ToString(Formatting.None);
            Log.Error(readable);
            lock (fileLock)
            {
                try
                {
                    File.AppendAllText(failedLogFile, Log.Redact(readable) + Environment.NewLine + json + Environment.NewLine);
                }
                catch (Exception io)
                {
                    Log.Error("Could not write " + failedLogFile, io);
                }
            }
        }

        // ============================================================== timer mode

        private async Task<bool> StartTimerAsync(int side, SideConfig cfg)
        {
            try
            {
                string timerId = await client.StartTimerAsync(PortalFor(cfg), cfg.project_id, cfg.task_id).ConfigureAwait(false);
                Log.Info("Started Zoho timer " + timerId + " for side " + side);
                SetState(NewState(side, cfg, DateTime.UtcNow, timerId));
                return true;
            }
            catch (Exception e)
            {
                Log.Error("Could not start Zoho timer for side " + side, e);
                notify("Timeular ERROR", "Could not start Zoho timer for " + Describe(side, cfg) + "!!!");
                return false;
            }
        }

        private async Task StopTimerAsync(DateTime at)
        {
            TrackerState s = state;
            if (s.timer_id == null) return;
            TimeSpan elapsed = at.ToUniversalTime() - s.start_utc;
            try
            {
                // never discard an adopted timer: it may have been running for hours before we started
                if (!s.start_unknown && elapsed.TotalSeconds < options.MinDurationSeconds)
                {
                    await client.DeleteTimerAsync(s.portal_id, s.timer_id).ConfigureAwait(false);
                    Log.Info("Timer " + s.timer_id + " ran " + (int)elapsed.TotalSeconds + " s (< " + options.MinDurationSeconds + " s), discarded");
                }
                else
                {
                    await client.StopTimerAsync(s.portal_id, s.timer_id, s.project_id, s.task_id, options.BillStatus, "Timeular").ConfigureAwait(false);
                    Log.Info("Stopped Zoho timer " + s.timer_id + " on " + DescribeState(s) + " after ~" + ZohoClient.FormatHours(elapsed));
                }
            }
            catch (Exception e)
            {
                Log.Error("Could not stop Zoho timer " + s.timer_id + " (" + DescribeState(s) + ")", e);
                notify("Timeular ERROR", "Could not stop Zoho timer for " + DescribeState(s) + " - please stop it in Zoho!!!");
            }
        }

        // =================================================================== state

        private TrackerState NewState(int side, SideConfig cfg, DateTime startUtc, string timerId)
        {
            return new TrackerState
            {
                mode = Mode,
                side = side,
                label = cfg.label,
                portal_id = PortalFor(cfg),
                project_id = cfg.project_id,
                task_id = cfg.task_id,
                start_utc = startUtc,
                last_seen_utc = DateTime.UtcNow,
                timer_id = timerId,
            };
        }

        private void SetState(TrackerState newState)
        {
            state = newState;
            SaveState();
        }

        private void Heartbeat(object unused)
        {
            // skip this tick if a side change is in progress
            if (!gate.Wait(0)) return;
            try
            {
                if (state != null && !restoredPending)
                {
                    state.last_seen_utc = DateTime.UtcNow;
                    SaveState();
                }
            }
            catch (Exception e)
            {
                Log.Warn("Heartbeat failed: " + e.Message);
            }
            finally
            {
                gate.Release();
            }
        }

        private TrackerState LoadState()
        {
            try
            {
                if (!File.Exists(stateFile)) return null;
                TrackerState s = JsonConvert.DeserializeObject<TrackerState>(File.ReadAllText(stateFile));
                if (s == null || s.side < 1 || s.side > 8 || string.IsNullOrEmpty(s.task_id)) return null;
                s.start_utc = DateTime.SpecifyKind(s.start_utc, DateTimeKind.Utc);
                s.last_seen_utc = DateTime.SpecifyKind(s.last_seen_utc, DateTimeKind.Utc);
                return s;
            }
            catch (Exception e)
            {
                Log.Warn("Ignoring unreadable " + stateFile + ": " + e.Message);
                return null;
            }
        }

        private void SaveState()
        {
            lock (fileLock)
            {
                try
                {
                    if (state == null)
                    {
                        if (File.Exists(stateFile)) File.Delete(stateFile);
                        return;
                    }
                    // write-then-replace so a crash mid-write never leaves a truncated state file
                    string tmp = stateFile + ".tmp";
                    File.WriteAllText(tmp, JsonConvert.SerializeObject(state, Formatting.Indented));
                    if (File.Exists(stateFile)) File.Replace(tmp, stateFile, null);
                    else File.Move(tmp, stateFile);
                }
                catch (Exception e)
                {
                    Log.Warn("Could not write " + stateFile + ": " + e.Message);
                }
            }
        }

        // ================================================================= helpers

        private SideConfig SideFor(int side)
        {
            SideConfig[] sides = options.Sides;
            if (sides == null || side < 0 || side >= sides.Length) return null;
            SideConfig cfg = sides[side];
            return cfg != null && cfg.IsMapped ? cfg : null;
        }

        private string PortalFor(SideConfig cfg)
        {
            return string.IsNullOrWhiteSpace(cfg.portal_id) ? options.PortalId : cfg.portal_id;
        }

        private string Describe(int side, SideConfig cfg)
        {
            string name;
            if (taskNames.TryGetValue(side, out name)) return string.IsNullOrWhiteSpace(cfg.label) ? name : cfg.label + " (" + name + ")";
            return string.IsNullOrWhiteSpace(cfg.label) ? "task " + cfg.task_id : cfg.label;
        }

        private string DescribeState(TrackerState s)
        {
            SideConfig cfg = new SideConfig { label = s.label, project_id = s.project_id, task_id = s.task_id };
            return Describe(s.side, cfg);
        }

        public void Dispose()
        {
            if (heartbeat != null) heartbeat.Dispose();
        }
    }
}
