using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Timeular
{
    /// <summary>Raised when an access token cannot be obtained from Zoho Accounts.</summary>
    public class ZohoAuthException : Exception
    {
        public ZohoAuthException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// Zoho OAuth2 helper. Exchanges a long-lived refresh token (generated once via a
    /// Self Client in the Zoho API Console) for a short-lived (~1h) access token, caches it
    /// in memory and refreshes it shortly before expiry or after the API answered 401.
    ///
    /// Endpoint: POST {accounts_url}/oauth/v2/token
    ///   grant_type=refresh_token&amp;client_id=..&amp;client_secret=..&amp;refresh_token=..
    /// The accounts URL is data-center specific (accounts.zoho.com / .eu / .in / .com.au / .jp ...).
    /// </summary>
    public class ZohoAuth
    {
        // refresh this long before Zoho's stated expiry to avoid racing the deadline
        private static readonly TimeSpan ExpirySafetyMargin = TimeSpan.FromSeconds(60);

        private readonly HttpClient http;
        private readonly string tokenUrl;
        private readonly string clientId;
        private readonly string clientSecret;
        private readonly string refreshToken;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

        private string accessToken;
        private DateTime validUntilUtc = DateTime.MinValue;

        public ZohoAuth(HttpClient http, string accountsUrl, string clientId, string clientSecret, string refreshToken)
        {
            this.http = http;
            this.tokenUrl = accountsUrl.TrimEnd('/') + "/oauth/v2/token";
            this.clientId = clientId;
            this.clientSecret = clientSecret;
            this.refreshToken = refreshToken;
        }

        /// <summary>Returns a valid access token, refreshing it if missing or about to expire.</summary>
        public async Task<string> GetAccessTokenAsync()
        {
            string current = accessToken;
            if (current != null && DateTime.UtcNow < validUntilUtc) return current;

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // another caller may have refreshed while we were waiting
                if (accessToken != null && DateTime.UtcNow < validUntilUtc) return accessToken;
                await RefreshAsync().ConfigureAwait(false);
                return accessToken;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Called after the API rejected <paramref name="rejectedToken"/> with 401. Forces a refresh
        /// unless a concurrent caller already replaced that token.
        /// </summary>
        public async Task<string> RefreshAfterUnauthorizedAsync(string rejectedToken)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (accessToken != null && accessToken != rejectedToken && DateTime.UtcNow < validUntilUtc)
                    return accessToken;
                accessToken = null;
                await RefreshAsync().ConfigureAwait(false);
                return accessToken;
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task RefreshAsync()
        {
            Log.Info("Zoho: refreshing access token via " + tokenUrl);
            FormUrlEncodedContent form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("client_id", clientId),
                new KeyValuePair<string, string>("client_secret", clientSecret),
                new KeyValuePair<string, string>("refresh_token", refreshToken),
            });

            HttpResponseMessage response;
            try
            {
                response = await http.PostAsync(tokenUrl, form).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                throw Fail("network error contacting Zoho Accounts: " + e.Message, e);
            }
            catch (TaskCanceledException e)
            {
                throw Fail("timeout contacting Zoho Accounts", e);
            }

            string body;
            using (response)
            {
                body = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw Fail("token refresh failed: HTTP " + (int)response.StatusCode + ": " + Log.Truncate(body));
            }

            JObject json;
            try
            {
                json = JObject.Parse(body);
            }
            catch (JsonException)
            {
                throw Fail("token refresh failed: unexpected response: " + Log.Truncate(body));
            }

            // Zoho answers HTTP 200 + {"error":"invalid_code"} for a bad/revoked refresh token,
            // {"error":"invalid_client"} for a wrong client id/secret or wrong data center.
            JToken error = json["error"];
            if (error != null)
                throw Fail("token refresh rejected by Zoho: " + error.ToString() +
                           " (check client_id/client_secret/refresh_token and that accounts_url matches your data center)");

            string token = (string)json["access_token"];
            if (string.IsNullOrEmpty(token))
                throw Fail("token refresh failed: no access_token in response: " + Log.Truncate(body));

            int expiresIn = NormalizeExpiresIn(json["expires_in_sec"] ?? json["expires_in"]);
            accessToken = token;
            TimeSpan lifetime = TimeSpan.FromSeconds(expiresIn);
            validUntilUtc = DateTime.UtcNow + (lifetime > ExpirySafetyMargin + ExpirySafetyMargin ? lifetime - ExpirySafetyMargin : lifetime);
            Log.Info("Zoho: access token refreshed, valid for ~" + (expiresIn / 60) + " min");
        }

        private static ZohoAuthException Fail(string message, Exception inner = null)
        {
            Log.Error("Zoho auth: " + message);
            return new ZohoAuthException(message, inner);
        }

        /// <summary>Zoho has returned expires_in both in seconds and in milliseconds; normalise to seconds.</summary>
        internal static int NormalizeExpiresIn(JToken raw)
        {
            int n;
            if (raw == null || !int.TryParse(raw.ToString(), out n)) return 3600;
            if (n > 86400) n = n / 1000;
            return n < 1 ? 1 : n;
        }
    }
}
