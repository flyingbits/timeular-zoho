using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Timeular
{
    /// <summary>Raised when a Zoho Projects API call fails (HTTP error or network error).</summary>
    public class ZohoApiException : Exception
    {
        /// <summary>HTTP status code, or 0 for network errors/timeouts.</summary>
        public int StatusCode { get; private set; }
        public string ResponseBody { get; private set; }

        public ZohoApiException(int statusCode, string responseBody, string message, Exception inner = null)
            : base(message, inner)
        {
            StatusCode = statusCode;
            ResponseBody = responseBody;
        }
    }

    /// <summary>One completed block of time to be logged against a Zoho task.</summary>
    public class TimeLogEntry
    {
        public string PortalId;
        public string ProjectId;
        public string TaskId;
        public string OwnerZpuid;   // the Zoho Projects user the time is logged for (required by Zoho)
        public DateTime Start;      // local time
        public DateTime End;        // local time, same calendar day as Start (or midnight after)
        public string BillStatus;   // "Billable" or "Non Billable"
        public string LogName;
        public string Notes;

        public TimeSpan Duration { get { return End - Start; } }
    }

    /// <summary>
    /// Thin wrapper around the Zoho Projects REST API V3 (https://projectsapi.zoho.com/api/v3).
    /// Endpoint paths and payloads mirror the flyingbits/zoho-cli implementation and the official
    /// V3 docs (projects.zoho.com/api-docs); see README "Zoho API reference" for sources.
    ///
    /// Retry policy:
    ///  - 401: force a token refresh and retry once (the request was rejected, so this is safe).
    ///  - 429: wait (Retry-After or 5 s) and retry once.
    ///  - 5xx / network error / timeout: retried twice (1 s, 3 s) ONLY for idempotent calls.
    ///    Creating a time log is never retried on these, because the server may already have
    ///    stored it and a retry would double-book time. The caller records the failure instead.
    /// </summary>
    public class ZohoClient
    {
        /// <summary>Timer endpoints live under /portal/{portal}/{TimerPath}. See README for how this was verified.</summary>
        public const string TimerPath = "timelogs/timers";

        private static readonly int[] RetryDelaysMs = { 1000, 3000 };

        private readonly HttpClient http;
        private readonly ZohoAuth auth;
        private readonly string apiBase;

        public ZohoClient(HttpClient http, ZohoAuth auth, string apiBase)
        {
            this.http = http;
            this.auth = auth;
            this.apiBase = apiBase.TrimEnd('/');
        }

        // ---------------------------------------------------------------- tasks

        /// <summary>GET /portal/{portal}/projects/{project}/tasks/{task} - used to validate side mappings.</summary>
        public Task<JToken> GetTaskAsync(string portalId, string projectId, string taskId)
        {
            return RequestAsync(HttpMethod.Get, "portal/" + portalId + "/projects/" + projectId + "/tasks/" + taskId, null, true);
        }

        // ------------------------------------------------------------ time logs

        /// <summary>
        /// POST /portal/{portal}/addbulktimelogs with form field log_object = JSON array (one entry).
        /// Returns the created time log id if the response contains one, otherwise null.
        /// </summary>
        public async Task<string> AddTaskTimeLogAsync(TimeLogEntry entry)
        {
            JArray logObject = new JArray(BuildLogObject(entry));
            FormUrlEncodedContent Form()
            {
                return new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("log_object", logObject.ToString(Formatting.None))
                });
            }

            JToken response = await RequestAsync(HttpMethod.Post, "portal/" + entry.PortalId + "/addbulktimelogs", Form, false)
                .ConfigureAwait(false);
            return ExtractTimeLogId(response);
        }

        internal static JObject BuildLogObject(TimeLogEntry entry)
        {
            // owner_zpuid is effectively required: without it Zoho answered HTTP 500
            // OPERATIONAL_VALIDATION_ERROR in live testing (2026-12-19), with it 200.
            JObject log = new JObject
            {
                ["project_id"] = entry.ProjectId,
                ["item_id"] = entry.TaskId,
                ["type"] = "task",
                ["date"] = entry.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["hours"] = FormatHours(entry.Duration),
                ["bill_status"] = entry.BillStatus,
                ["log_name"] = entry.LogName,
                ["notes"] = entry.Notes,
            };
            if (!string.IsNullOrWhiteSpace(entry.OwnerZpuid)) log["owner_zpuid"] = entry.OwnerZpuid;
            return log;
        }

        /// <summary>
        /// Duration as "HH:MM", rounded to the nearest minute (Zoho's granularity).
        /// Live-verified 2026-12-19: "00:02" was stored as billable_hours "00:02".
        /// </summary>
        public static string FormatHours(TimeSpan duration)
        {
            int minutes = (int)Math.Round(duration.TotalMinutes, MidpointRounding.AwayFromZero);
            if (minutes < 0) minutes = 0;
            return (minutes / 60).ToString("00", CultureInfo.InvariantCulture) + ":" +
                   (minutes % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>Response shape (live-verified): {"time_logs":[{"date":..,"log_details":[{"id":..}]}]}; falls back to any "id".</summary>
        internal static string ExtractTimeLogId(JToken response)
        {
            if (response == null || response.Type != JTokenType.Object) return null;
            JToken id = response.SelectToken("time_logs[0].log_details[0].id")
                        ?? response.SelectToken("timelogs[0].id")
                        ?? response.SelectToken("log_details[0].id")
                        ?? response["id"];
            return id == null ? null : id.ToString();
        }

        /// <summary>DELETE /portal/{portal}/projects/{project}/logs/{log} with body {"module":"task"} (as zoho-cli does).</summary>
        public Task<JToken> DeleteTaskTimeLogAsync(string portalId, string projectId, string logId)
        {
            return RequestAsync(new HttpMethod("DELETE"), "portal/" + portalId + "/projects/" + projectId + "/logs/" + logId,
                () => Json(new JObject { ["module"] = "task" }), true);
        }

        // --------------------------------------------------------------- timers

        /// <summary>GET /portal/{portal}/timelogs/timers - the current user's running timers.</summary>
        public Task<JToken> GetRunningTimersAsync(string portalId)
        {
            return RequestAsync(HttpMethod.Get, "portal/" + portalId + "/" + TimerPath, null, true);
        }

        /// <summary>POST /portal/{portal}/timelogs/timers - start a timer on a task. Returns the timer id.</summary>
        public async Task<string> StartTimerAsync(string portalId, string projectId, string taskId)
        {
            JObject body = new JObject
            {
                ["entity_id"] = taskId,
                ["project_id"] = projectId,
                ["module_name"] = "tasks",
            };
            // not idempotent: a retry after a lost response could start a second timer
            JToken response = await RequestAsync(HttpMethod.Post, "portal/" + portalId + "/" + TimerPath, () => Json(body), false)
                .ConfigureAwait(false);
            JToken id = response == null || response.Type != JTokenType.Object
                ? null
                : (response["id"] ?? response.SelectToken("timer.id") ?? response.SelectToken("timer[0].id"));
            if (id == null)
                throw new ZohoApiException(200, response == null ? null : response.ToString(), "timer started but no timer id in response");
            return id.ToString();
        }

        /// <summary>PATCH /portal/{portal}/timelogs/timers/{timer}/stop - stops the timer and creates a time log.</summary>
        public Task<JToken> StopTimerAsync(string portalId, string timerId, string projectId, string taskId, string billStatus, string notes)
        {
            JObject body = new JObject
            {
                ["item_id"] = taskId,
                ["project_id"] = projectId,
                ["type"] = "task",
                ["bill_status"] = billStatus,
                ["notes"] = notes,
            };
            return RequestAsync(new HttpMethod("PATCH"), "portal/" + portalId + "/" + TimerPath + "/" + timerId + "/stop",
                () => Json(body), true);
        }

        /// <summary>DELETE /portal/{portal}/timelogs/timers/{timer} - discard a timer without logging time.</summary>
        public Task<JToken> DeleteTimerAsync(string portalId, string timerId)
        {
            return RequestAsync(new HttpMethod("DELETE"), "portal/" + portalId + "/" + TimerPath + "/" + timerId, null, true);
        }

        // -------------------------------------------------------------- plumbing

        private static HttpContent Json(JToken body)
        {
            return new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
        }

        /// <summary>
        /// Sends an authenticated request to {apiBase}/{path}. <paramref name="content"/> is a factory
        /// because an HttpContent cannot be re-sent after a retry.
        /// Returns the parsed JSON body (null for an empty body). Throws ZohoApiException / ZohoAuthException.
        /// </summary>
        public async Task<JToken> RequestAsync(HttpMethod method, string path, Func<HttpContent> content, bool idempotent)
        {
            string url = apiBase + "/" + path.TrimStart('/');
            bool authRetried = false;
            bool throttleRetried = false;
            int transientRetries = 0;

            while (true)
            {
                string token = await auth.GetAccessTokenAsync().ConfigureAwait(false);

                HttpRequestMessage request = new HttpRequestMessage(method, url);
                request.Headers.TryAddWithoutValidation("Authorization", "Zoho-oauthtoken " + token);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                if (content != null) request.Content = content();

                Log.Info("Zoho -> " + method + " " + url);
                HttpResponseMessage response;
                try
                {
                    response = await http.SendAsync(request).ConfigureAwait(false);
                }
                catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException)
                {
                    string what = e is TaskCanceledException ? "timeout" : "network error";
                    if (idempotent && transientRetries < RetryDelaysMs.Length)
                    {
                        Log.Warn("Zoho " + method + " " + path + ": " + what + " (" + e.Message + "), retrying in " + RetryDelaysMs[transientRetries] + " ms");
                        await Task.Delay(RetryDelaysMs[transientRetries++]).ConfigureAwait(false);
                        continue;
                    }
                    Log.Error("Zoho " + method + " " + path + ": " + what + ": " + e.Message);
                    throw new ZohoApiException(0, null, method + " " + path + ": " + what + ": " + e.Message, e);
                }
                finally
                {
                    request.Dispose();
                }

                using (response)
                {
                    int status = (int)response.StatusCode;
                    string body = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Log.Info("Zoho <- " + status + " " + method + " " + path);

                    if (response.IsSuccessStatusCode)
                        return Parse(body);

                    if (status == 401 && !authRetried)
                    {
                        authRetried = true;
                        Log.Warn("Zoho 401 (" + Log.Truncate(body, 300) + "), refreshing token and retrying once");
                        await auth.RefreshAfterUnauthorizedAsync(token).ConfigureAwait(false);
                        continue;
                    }
                    if (status == 429 && !throttleRetried)
                    {
                        throttleRetried = true;
                        TimeSpan wait = TimeSpan.FromSeconds(5);
                        if (response.Headers.RetryAfter != null && response.Headers.RetryAfter.Delta.HasValue
                            && response.Headers.RetryAfter.Delta.Value < TimeSpan.FromSeconds(60))
                            wait = response.Headers.RetryAfter.Delta.Value;
                        Log.Warn("Zoho 429 rate limited, retrying once in " + wait.TotalSeconds + " s");
                        await Task.Delay(wait).ConfigureAwait(false);
                        continue;
                    }
                    if (status >= 500 && idempotent && transientRetries < RetryDelaysMs.Length)
                    {
                        Log.Warn("Zoho " + status + " on " + method + " " + path + ", retrying in " + RetryDelaysMs[transientRetries] + " ms");
                        await Task.Delay(RetryDelaysMs[transientRetries++]).ConfigureAwait(false);
                        continue;
                    }

                    Log.Error("Zoho " + method + " " + path + " failed: HTTP " + status + ": " + Log.Truncate(body));
                    throw new ZohoApiException(status, body, method + " " + path + " failed: HTTP " + status + ": " + Log.Truncate(body, 300));
                }
            }
        }

        private static JToken Parse(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                return JToken.Parse(body);
            }
            catch (JsonException)
            {
                return new JValue(body);
            }
        }
    }
}
