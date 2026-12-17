using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Forms;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using System.Windows.Forms;

namespace RBX_Alt_Manager
{
    public class Account : IComparable<Account>
    {
        public bool Valid;
        public string SecurityToken;
        public string Username;
        public DateTime LastUse;
        public string LastAuthError { get; private set; } = string.Empty;
        // Why the last Job ID could not be turned into a concrete server (empty = no problem).
        public string LastJobError { get; private set; } = string.Empty;

        // "AllowPublicJoin=false" (the default) means: never hand the client a launch that
        // Roblox would resolve through matchmaking, i.e. never land on a public server.
        private static bool AllowPublicJoin => AccountManager.General != null && AccountManager.General.Get<bool>("AllowPublicJoin");

        private string PublicJoinBlocked(string Reason, string Details)
        {
            AuthDebug.Log($"JOIN BLOCKED user={Username} reason={Reason} details={AuthDebug.Trunc(Details, 200)}");

            return $"ERROR: Refusing to launch - that would put the account on a public server.\n{Reason}\n{Details}\n\nRAM only launches when the target is a concrete server (private server link, access code, or job id).\nTo allow public joins anyway, set \"AllowPublicJoin=true\" in RAMSettings.ini.";
        }
        private string _Alias = "";
        private string _Description = "";
        private string _Password = "";
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Group { get; set; } = "Default";
        public long UserID;
        public Dictionary<string, string> Fields = new Dictionary<string, string>();
        public DateTime LastAttemptedRefresh;
        [JsonIgnore] public DateTime PinUnlocked;
        [JsonIgnore] public DateTime TokenSet;
        [JsonIgnore] public DateTime LastAppLaunch;
        [JsonIgnore] public string CSRFToken;
        [JsonIgnore] public UserPresence Presence;

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

        public int CompareTo(Account compareTo)
        {
            if (compareTo == null)
                return 1;
            else
                return Group.CompareTo(compareTo.Group);
        }

        public string BrowserTrackerID;

        public string Alias
        {
            get => _Alias;
            set
            {
                if (value == null || value.Length > 50)
                    return;

                _Alias = value;
                AccountManager.SaveAccounts();
            }
        }
        public string Description
        {
            get => _Description;
            set
            {
                if (value == null || value.Length > 5000)
                    return;

                _Description = value;
                AccountManager.SaveAccounts();
            }
        }
        public string Password
        {
            get => _Password;
            set
            {
                if (value == null || value.Length > 5000)
                    return;

                _Password = value;
                AccountManager.SaveAccounts();
            }
        }

        public Account() { }

        public Account(string Cookie, string AccountJSON = null)
        {
            SecurityToken = Cookie;
            
            AccountJSON ??= AccountManager.MainClient.Execute(MakeRequest("my/account/json", Method.Get)).Content;

            if (!string.IsNullOrEmpty(AccountJSON) && Utilities.TryParseJson(AccountJSON, out AccountJson Data))
            {
                Username = Data.Name;
                UserID = Data.UserId;

                Valid = true;

                LastUse = DateTime.Now;

                AccountManager.LastValidAccount = this;
            }
        }

        public RestRequest MakeRequest(string url, Method method = Method.Get)
        {
            AuthDebug.Log($"REQ {url} cookieLen={(SecurityToken == null ? -1 : SecurityToken.Length)} cookie={AuthDebug.Tail8(SecurityToken)}");

            return new RestRequest(url, method).AddCookie(".ROBLOSECURITY", SecurityToken, "/", ".roblox.com");
        }

        public bool GetAuthTicket(out string Ticket)
        {
            Ticket = string.Empty;
            LastAuthError = string.Empty;

            if (!GetCSRFToken(out string Token))
            {
                LastAuthError = "CSRF: " + Token;

                return false;
            }

            RestRequest request = MakeRequest("/v1/authentication-ticket/", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", "https://www.roblox.com/games/4924922222/Brookhaven-RP").AddHeader("Content-Type", "application/x-www-form-urlencoded");

            RestResponse response = AccountManager.AuthClient.Execute(request);

            AuthDebug.Log($"TICKET RESP status={(int)response.StatusCode} finalUri={response.ResponseUri} hdrs=[{AuthDebug.Headers(response)}] body={AuthDebug.Trunc(response.Content, 300)}");

            Parameter TicketHeader = response.Headers.FirstOrDefault(x => x.Name == "rbx-authentication-ticket");

            if (TicketHeader != null)
            {
                Ticket = (string)TicketHeader.Value;

                return true;
            }

            LastAuthError = $"TICKET [{(int)response.StatusCode} {response.StatusCode}] {AuthDebug.Trunc(response.Content, 200)}";

            return false;
        }

        private static readonly Regex JobGuidRegex = new Regex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
        private static readonly Regex AnyGuidRegex = new Regex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");

        // Resolves a Roblox share link (roblox.com/share?code=...&type=Server or /share-links?code=...)
        // the same way the official RAM / web client does: POST apis.roblox.com/sharelinks/v1/resolve-link
        // with the session's XSRF token and the link type. A private-server share link turns into a
        // VIP link (handled by the JoinVIP branch of JoinServer); an experience invite turns into a
        // server instance id (joined via RequestGameJob).
        private async Task<RestResponse> ResolveShareLinkRequest(string LinkId, string LinkType, string CsrfToken)
        {
            RestRequest request = MakeRequest("https://apis.roblox.com/sharelinks/v1/resolve-link", Method.Post)
                .AddHeader("X-CSRF-TOKEN", CsrfToken)
                .AddHeader("Content-Type", "application/json");

            request.AddJsonBody(new { linkId = LinkId, linkType = LinkType });

            return await AccountManager.MainClient.ExecuteAsync(request);
        }

        private async Task<string> ResolveShareLinkJobId(string ShareUrl, string CsrfToken, long PlaceID)
        {
            Match CodeMatch = Regex.Match(ShareUrl, "[?&]code=([A-Za-z0-9-]{8,})");

            if (!CodeMatch.Success) return null;

            string LinkId = CodeMatch.Groups[1].Value;
            Match TypeMatch = Regex.Match(ShareUrl, "[?&]type=([A-Za-z0-9-]+)");
            string LinkType = TypeMatch.Success ? TypeMatch.Groups[1].Value : "Server";

            RestResponse response = await ResolveShareLinkRequest(LinkId, LinkType, CsrfToken);

            AuthDebug.Log($"SHARE RESOLVE status={(int)response.StatusCode} body={AuthDebug.Trunc(response.Content, 1000)}");

            // 403 "XSRF token invalid" means the token went stale between the CSRF fetch (AuthClient)
            // and this call (MainClient) - both are process-wide clients shared by every account, so
            // their CSRF cookies drift out of sync. The next token always fixes it (authdebug.log:
            // 19:32:34 stale -> 403, 19:32:36 fresh -> 19:33:59 200), so retry once before giving up.
            // Giving up used to mean a silent public-server join.
            if ((int)response.StatusCode == 403 && (response.Content ?? string.Empty).Contains("XSRF"))
                if (GetCSRFToken(out string Fresh) && !string.IsNullOrEmpty(Fresh) && Fresh != CsrfToken)
                {
                    AuthDebug.Log($"SHARE RESOLVE retrying with fresh token {Fresh}");

                    response = await ResolveShareLinkRequest(LinkId, LinkType, Fresh);

                    AuthDebug.Log($"SHARE RESOLVE retry status={(int)response.StatusCode} body={AuthDebug.Trunc(response.Content, 1000)}");
                }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                string Detail = Regex.Match(response.Content ?? string.Empty, "\"message\":\"([^\"]+)\"") is Match MsgMatch && MsgMatch.Success ? ": " + MsgMatch.Groups[1].Value : string.Empty;

                LastJobError = $"Could not resolve the share link (HTTP {(int)response.StatusCode} {response.StatusCode}{Detail}).";

                return null;
            }

            try
            {
                JObject Data = JObject.Parse(response.Content);

                // Private server share link (type=Server): join it like a VIP link
                // (existing JoinVIP flow in JoinServer). The code to pass is the linkCode field.
                JToken Private = Data["privateServerInviteData"];
                string PrivateStatus = Private?["status"]?.Value<string>() ?? string.Empty;
                string PrivateLinkCode = Private?["linkCode"]?.Value<string>();

                if (PrivateStatus == "Valid" && !string.IsNullOrEmpty(PrivateLinkCode))
                {
                    long PrivatePlaceId = Private?["placeId"]?.Value<long>() ?? PlaceID;
                    string VipUrl = string.Format("https://www.roblox.com/games/{0}?privateServerLinkCode={1}", PrivatePlaceId, PrivateLinkCode);

                    AuthDebug.Log($"SHARE RESOLVE private server link: {VipUrl}");

                    return VipUrl;
                }

                // Experience invite: join the specific server instance.
                JToken Invite = Data["experienceInviteData"];
                string InviteStatus = Invite?["status"]?.Value<string>() ?? string.Empty;
                string InstanceId = Invite?["instanceId"]?.Value<string>();

                if (InviteStatus == "Valid" && !string.IsNullOrEmpty(InstanceId) && AnyGuidRegex.IsMatch(InstanceId))
                {
                    AuthDebug.Log($"SHARE RESOLVE resolved jobId={InstanceId} (experienceInviteData.instanceId)");

                    return InstanceId;
                }

                if (string.IsNullOrEmpty(PrivateLinkCode) && string.IsNullOrEmpty(InstanceId))
                {
                    AuthDebug.Log($"SHARE RESOLVE no usable link data (privateStatus={PrivateStatus})");

                    LastJobError = $"The share link resolved but carries no usable server target (private server status: {(string.IsNullOrEmpty(PrivateStatus) ? "none" : PrivateStatus)}).";

                    return null;
                }

                // Last resort: scan the whole response for a server instance GUID.
                Match m = AnyGuidRegex.Match(response.Content);

                if (m.Success)
                {
                    AuthDebug.Log($"SHARE RESOLVE resolved jobId={m.Value} (scanned full response)");

                    return m.Value;
                }

                AuthDebug.Log("SHARE RESOLVE valid link but no server id found in response");

                LastJobError = "Roblox resolved the share link but returned no server id in it.";

                return null;
            }
            catch (Exception e)
            {
                AuthDebug.Log("SHARE RESOLVE parse error: " + e.Message);

                LastJobError = $"Could not read the share link response ({e.Message}).";

                return null;
            }
        }

        // The Job ID box can hold a GUID, a private server link, or a plain game URL
        // (e.g. copied from the browser). Plain URLs and stale (dead) servers break the
        // launch with "This experience has ended, or the server became unavailable...".
        // Normalize to a usable JobId or fall back to a generic join (what a manual
        // in-game reconnect does).
        internal async Task<string> NormalizeJobId(long PlaceID, string JobID, string CsrfToken)
        {
            LastJobError = string.Empty;

            if (string.IsNullOrWhiteSpace(JobID)) return string.Empty;

            JobID = JobID.Trim();

            if (JobID.Contains("privateServerLinkCode=")) return JobID; // VIP link, handled by JoinServer

            Match JobInUrl = Regex.Match(JobID, "[?&]jobId=([0-9a-fA-F-]{36})", RegexOptions.IgnoreCase);

            if (JobInUrl.Success) return JobInUrl.Groups[1].Value;

            if (JobID.Contains("://"))
            {
                // Roblox share link to a specific server (e.g. https://www.roblox.com/share?code=...&type=Server)
                string ShareJob = await ResolveShareLinkJobId(JobID, CsrfToken, PlaceID);

                if (!string.IsNullOrEmpty(ShareJob)) return ShareJob;

                AuthDebug.Log($"JobID is a URL without a resolvable server id: {AuthDebug.Trunc(JobID, 200)}");

                if (string.IsNullOrEmpty(LastJobError))
                    LastJobError = "The Job ID link does not point at a server Roblox can resolve.";

                return string.Empty;
            }

            if (JobGuidRegex.IsMatch(JobID))
            {
                bool? Live = await IsJobIdLive(PlaceID, JobID);

                if (Live == true) return JobID;

                if (Live == false)
                {
                    AuthDebug.Log($"JobID {JobID} is not in the live server list for place {PlaceID}");

                    LastJobError = $"Job id {JobID} is not a live server for place {PlaceID} any more (the server ended or was not in the list).";

                    return string.Empty;
                }

                AuthDebug.Log($"JobID liveness check failed for place {PlaceID}, keeping JobID {JobID}");

                return JobID;
            }

            AuthDebug.Log($"JobID not recognized: {AuthDebug.Trunc(JobID, 120)}");

            LastJobError = $"RAM does not understand that Job ID ({AuthDebug.Trunc(JobID, 120)}). Use a private server link, a roblox.com/share link, or a job id.";

            return string.Empty;
        }

        private static async Task<bool?> IsJobIdLive(long PlaceID, string JobID)
        {
            RestClient Client = ServerList.GamesClient ?? new RestClient("https://games.roblox.com/");
            int Pages = Math.Max(3, AccountManager.General.Get<int>("ShufflePageCount"));
            string Cursor = string.Empty;

            for (int Page = 0; Page < Pages; Page++)
            {
                RestRequest request = new RestRequest("v1/games/" + PlaceID + "/servers/public?sortOrder=Asc&limit=100" + (string.IsNullOrEmpty(Cursor) ? string.Empty : "&cursor=" + Cursor), Method.Get);
                RestResponse response = await Client.ExecuteAsync(request);

                if (response == null || !response.IsSuccessful) return null;

                JObject Servers;

                try { Servers = JObject.Parse(response.Content); }
                catch { return null; }

                if (!Servers.ContainsKey("data")) return null;

                foreach (JToken a in Servers["data"])
                    if (string.Equals(a["id"]?.Value<string>(), JobID, StringComparison.OrdinalIgnoreCase))
                        return true;

                Cursor = Servers["nextPageCursor"]?.Value<string>() ?? string.Empty;

                if (string.IsNullOrEmpty(Cursor))
                    return false; // walked the whole list, the server really is gone
            }

            // Pagination budget ran out on a very large game. Report "unknown" instead of "not live":
            // the caller keeps the job id, and a dead job id fails loudly in the client. Guessing
            // "not live" here would block legitimate Server List joins.
            return null;
        }

        private static bool IsTransientRobloxError(string Detail)
        {
            int Status = ExtractStatusCode(Detail);

            return Status >= 500 && Status <= 599;
        }

        private static int ExtractStatusCode(string Detail)
        {
            if (string.IsNullOrEmpty(Detail)) return 0;

            Match m = Regex.Match(Detail, @"\[(\d{3}) ");

            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        public bool GetCSRFToken(out string Result)
        {
            RestRequest request = MakeRequest("v1/authentication-ticket/", Method.Post).AddHeader("Referer", "https://www.roblox.com/games/4924922222/Brookhaven-RP");

            RestResponse response = AccountManager.AuthClient.Execute(request);

            AuthDebug.Log($"CSRF RESP status={(int)response.StatusCode} finalUri={response.ResponseUri} hdrs=[{AuthDebug.Headers(response)}]");

            if (response.StatusCode != HttpStatusCode.Forbidden)
            {
                AuthDebug.Log("CSRF FAIL non-403 body=" + AuthDebug.Trunc(response.Content, 300));

                Result = $"[{(int)response.StatusCode} {response.StatusCode}] {response.Content}";

                return false;
            }

            Parameter result = response.Headers.FirstOrDefault(x => x.Name == "x-csrf-token");

            string Token = string.Empty;

            if (result != null)
            {
                Token = (string)result.Value;
                LastUse = DateTime.Now;

                AccountManager.LastValidAccount = this;
                AccountManager.SaveAccounts();
            }

            CSRFToken = Token;
            TokenSet = DateTime.Now;
            Result = Token;

            return !string.IsNullOrEmpty(Result);
        }

        public bool CheckPin(bool Internal = false)
        {
            if (!GetCSRFToken(out _))
            {
                if (!Internal) MessageBox.Show("Сессия аккаунта недействительна!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

                return false;
            }

            if (DateTime.Now < PinUnlocked)
                return true;

            RestRequest request = MakeRequest("v1/account/pin/", Method.Get).AddHeader("Referer", "https://www.roblox.com/");

            RestResponse response = AccountManager.AuthClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                JObject pinInfo = JObject.Parse(response.Content);

                if (!pinInfo["isEnabled"].Value<bool>() || (pinInfo["unlockedUntil"].Type != JTokenType.Null && pinInfo["unlockedUntil"].Value<int>() > 0)) return true;
            }

            if (!Internal) MessageBox.Show("Нужен пин-код!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool UnlockPin(string Pin)
        {
            if (Pin.Length != 4) return false;
            if (CheckPin(true)) return true;

            if (!GetCSRFToken(out string Token)) return false;

            RestRequest request = MakeRequest("v1/account/pin/unlock", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded")
                .AddParameter("pin", Pin);

            RestResponse response = AccountManager.AuthClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                JObject pinInfo = JObject.Parse(response.Content);

                if (pinInfo["isEnabled"].Value<bool>() && pinInfo["unlockedUntil"].Value<int>() > 0)
                    PinUnlocked = DateTime.Now.AddSeconds(pinInfo["unlockedUntil"].Value<int>());

                if (PinUnlocked > DateTime.Now)
                {
                    MessageBox.Show("Пин-код разблокирован на 5 минут", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                    return true;
                }
            }

            return false;
        }

        public async Task<string> GetEmailJSON()
        {
            RestRequest DataRequest = MakeRequest("v1/email", Method.Get);

            RestResponse response = await AccountManager.AccountClient.ExecuteAsync(DataRequest);

            return response.Content;
        }

        public async Task<JToken> GetMobileInfo()
        {
            RestRequest DataRequest = MakeRequest("mobileapi/userinfo", Method.Get);

            RestResponse response = await AccountManager.MainClient.ExecuteAsync(DataRequest);

            if (response.StatusCode == HttpStatusCode.OK && Utilities.TryParseJson(response.Content, out JToken Data))
                return Data;

            return null;
        }

        public async Task<JToken> GetUserInfo()
        {
            RestRequest DataRequest = MakeRequest($"v1/users/{UserID}", Method.Get);

            RestResponse response = await AccountManager.UsersClient.ExecuteAsync(DataRequest);

            if (response.StatusCode == HttpStatusCode.OK && Utilities.TryParseJson(response.Content, out JToken Data))
                return Data;

            return null;
        }

        public async Task<long> GetRobux() => (await GetMobileInfo())?["RobuxBalance"]?.Value<long>() ?? 0;

        public bool SetFollowPrivacy(int Privacy)
        {
            if (!CheckPin()) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest request = MakeRequest("account/settings/follow-me-privacy", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/my/account")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded");

            switch (Privacy)
            {
                case 0:
                    request.AddParameter("FollowMePrivacy", "All");
                    break;
                case 1:
                    request.AddParameter("FollowMePrivacy", "Followers");
                    break;
                case 2:
                    request.AddParameter("FollowMePrivacy", "Following");
                    break;
                case 3:
                    request.AddParameter("FollowMePrivacy", "Friends");
                    break;
                case 4:
                    request.AddParameter("FollowMePrivacy", "NoOne");
                    break;
            }

            RestResponse response = AccountManager.MainClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK) return true;

            return false;
        }

        public bool ChangePassword(string Current, string New)
        {
            if (!CheckPin()) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest request = MakeRequest("v2/user/passwords/change", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded")
                .AddParameter("currentPassword", Current)
                .AddParameter("newPassword", New);

            RestResponse response = AccountManager.AuthClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                Password = New;

                var SToken = response.Cookies[".ROBLOSECURITY"];

                if (SToken != null)
                {
                    SecurityToken = SToken.Value;
                    AccountManager.SaveAccounts();
                }
                else
                    MessageBox.Show("При смене пароля вышла ошибка — нужно войти заново с новым паролем!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

                MessageBox.Show("Пароль изменён!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return true;
            }

            MessageBox.Show("Не удалось сменить пароль!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool ChangeEmail(string Password, string NewEmail)
        {
            if (!CheckPin()) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest request = MakeRequest("v1/email", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded")
                .AddParameter("password", Password)
                .AddParameter("emailAddress", NewEmail);

            RestResponse response = AccountManager.AccountClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                MessageBox.Show("Почта изменена!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return true;
            }

            MessageBox.Show("Не удалось сменить почту — возможно, пароль указан неверно!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool LogOutOfOtherSessions(bool Internal = false)
        {
            if (!CheckPin(Internal)) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest request = MakeRequest("authentication/signoutfromallsessionsandreauthenticate", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddHeader("Content-Type", "application/x-www-form-urlencoded");

            RestResponse response = AccountManager.MainClient.Execute(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                var SToken = response.Cookies[".ROBLOSECURITY"];

                if (SToken != null)
                {
                    SecurityToken = SToken.Value;
                    AccountManager.SaveAccounts(true);
                }
                else if (!Internal)
                    MessageBox.Show("Вышла ошибка — нужно войти заново!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

                if (!Internal) MessageBox.Show("Все остальные сессии завершены!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

                return true;
            }

            if (!Internal) MessageBox.Show("Не удалось завершить остальные сессии!", "Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        public bool TogglePlayerBlocked(string Username, ref bool Unblocked)
        {
            if (!CheckPin()) throw new Exception("Pin is Locked!");
            if (!AccountManager.GetUserID(Username, out long BlockeeID, out _)) throw new Exception($"Failed to obtain UserId of {Username}!");

            RestResponse BlockedResponse = GetBlockedList();

            if (!BlockedResponse.IsSuccessful) throw new Exception("Failed to obtain blocked users list!");

            string BlockedUsers = BlockedResponse.Content;

            if (!Regex.IsMatch(BlockedUsers, $"\\b{BlockeeID}\\b"))
                return BlockUserId($"{BlockeeID}").IsSuccessful;

            Unblocked = true;

            return BlockUserId($"{BlockeeID}", Unblock: true).IsSuccessful;
        }

        public RestResponse BlockUserId(string UserID, bool SkipPinCheck = false, HttpListenerContext Context = null, bool Unblock = false)
        {
            if (Context != null) Context.Response.StatusCode = 401;
            if (!SkipPinCheck && !CheckPin(true)) throw new Exception("Pin Locked");
            if (!GetCSRFToken(out string Token)) throw new Exception("Invalid X-CSRF-Token");

            RestRequest blockReq = MakeRequest($"v1/users/{UserID}/{(Unblock ? "unblock" : "block")}", Method.Post).AddHeader("X-CSRF-TOKEN", Token);

            RestResponse blockRes = AccountManager.AccountClient.Execute(blockReq);

            Program.Logger.Info($"Block Response for {UserID} | Unblocking: {Unblock}: [{blockRes.StatusCode}] {blockRes.Content}");

            if (Context != null)
                Context.Response.StatusCode = (int)blockRes.StatusCode;

            return blockRes;
        }

        public RestResponse UnblockUserId(string UserID, bool SkipPinCheck = false, HttpListenerContext Context = null) => BlockUserId(UserID, SkipPinCheck, Context, true);

        public bool UnblockEveryone(out string Response)
        {
            if (!CheckPin(true)) { Response = "Pin is Locked"; return false; }

            RestResponse response = GetBlockedList();

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK)
            {
                Task.Run(async () =>
                {
                    JObject List = JObject.Parse(response.Content);

                    if (List.ContainsKey("blockedUsers"))
                    {
                        foreach (var User in List["blockedUsers"])
                        {
                            if (!UnblockUserId(User["userId"].Value<string>(), true).IsSuccessful)
                            {
                                await Task.Delay(20000);

                                UnblockUserId(User["userId"].Value<string>(), true);

                                if (!CheckPin(true))
                                    break;
                            }
                        }
                    }
                });

                Response = "Unblocking Everyone";

                return true; 
            }

            Response = "Failed to unblock everyone";

            return false;
        }

        public RestResponse GetBlockedList(HttpListenerContext Context = null)
        {
            if (Context != null) Context.Response.StatusCode = 401;

            if (!CheckPin(true)) throw new Exception("Pin is Locked");

            RestRequest request = MakeRequest($"v1/users/get-detailed-blocked-users", Method.Get);

            RestResponse response = AccountManager.AccountClient.Execute(request);

            if (Context != null) Context.Response.StatusCode = (int)response.StatusCode;

            return response;
        }

        public bool ParseAccessCode(RestResponse response, out string Code)
        {
            Code = "";

            Match match = Regex.Match(response.Content, "Roblox.GameLauncher.joinPrivateGame\\(\\d+\\,\\s*'(\\w+\\-\\w+\\-\\w+\\-\\w+\\-\\w+)'");

            if (match.Success && match.Groups.Count == 2)
            {
                Code = match.Groups[1]?.Value ?? string.Empty;

                return true;
            }

            return false;
        }

        public async Task<string> JoinServer(long PlaceID, string JobID = "", bool FollowUser = false, bool JoinVIP = false, bool Internal = false) // oh god i am not refactoring everything to be async im sorry
        {
            if (string.IsNullOrEmpty(BrowserTrackerID))
            {
                Random r = new Random();

                BrowserTrackerID = r.Next(100000, 175000).ToString() + r.Next(100000, 900000).ToString(); // oh god this is ugly
            }

            try { ClientSettingsPatcher.PatchSettings(); } catch (Exception Ex) { Program.Logger.Error($"Failed to patch ClientAppSettings: {Ex}"); }

            AuthDebug.Log($"JOIN start user={Username} place={PlaceID} tracker={BrowserTrackerID}");

            if (!GetCSRFToken(out string Token))
            {
                if (IsTransientRobloxError(Token))
                    return $"ERROR: Temporary error on Roblox's side (HTTP {ExtractStatusCode(Token)}) - Roblox/Cloudflare infrastructure issue, not your account.\nTry again in a few minutes.\n({AuthDebug.Trunc(Token, 200)})";

                return $"ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\n{Token}";
            }

            if (AccountManager.ShuffleJobID && string.IsNullOrEmpty(JobID))
            {
                if (!AllowPublicJoin)
                    return PublicJoinBlocked("Shuffle is on: it picks a random public server.", $"Place: {PlaceID}");

                JobID = await Utilities.GetRandomJobId(PlaceID);
            }

            string RawJobID = JobID;

            if (JoinVIP)
                // The caller handed us a resolved private server access code (Server List VIP row).
                // Nothing to normalize - and normalizing it would reject it as an unknown Job ID.
                LastJobError = string.Empty;
            else
                JobID = await NormalizeJobId(PlaceID, JobID, Token);

            AuthDebug.Log($"JOIN resolved place={PlaceID} rawJob={(string.IsNullOrEmpty(RawJobID) ? "<empty>" : AuthDebug.Trunc(RawJobID, 200))} usedJob={(string.IsNullOrEmpty(JobID) ? (FollowUser ? "<follow user>" : "<generic join>") : JobID)}");

            // No concrete target means Roblox would matchmake us into some public server. Refuse here,
            // before the account's running processes are closed and before anything is launched.
            if (!AllowPublicJoin && !FollowUser && string.IsNullOrEmpty(JobID))
                return PublicJoinBlocked(string.IsNullOrEmpty(LastJobError) ? $"No server target was given for place {PlaceID}." : LastJobError,
                    $"Place: {PlaceID} | Job ID box: {(string.IsNullOrEmpty(RawJobID) ? "<empty>" : AuthDebug.Trunc(RawJobID, 160))}");

            if (GetAuthTicket(out string Ticket))
            {
                if (AccountManager.General.Get<bool>("AutoCloseLastProcess"))
                {
                    try
                    {
                        foreach(Process proc in Process.GetProcessesByName("RobloxPlayerBeta"))
                        {
                            var TrackerMatch = Regex.Match(proc.GetCommandLine(), @"\-b (\d+)");
                            string TrackerID = TrackerMatch.Success ? TrackerMatch.Groups[1].Value : string.Empty;

                            if (TrackerID == BrowserTrackerID)
                            {
                                try // ignore ObjectDisposedExceptions
                                {
                                    proc.CloseMainWindow();
                                    proc.CloseMainWindow(); // Allows Roblox to disconnect from the server so we don't get the "Same account launched" error

                                    // Give the client time to exit on its own. Hard-killing it (especially
                                    // while it is applying a self-update) corrupts client state and forces a
                                    // full client repair (-force) on the next launch, which closes every window.
                                    for (int i = 0; i < 50 && !proc.HasExited; i++)
                                        await Task.Delay(100);

                                    if (!proc.HasExited)
                                        proc.Kill(); // last resort
                                }
                                catch { }
                            }
                        }
                    }
                    catch (Exception x) { Program.Logger.Error($"An error occured attempting to close {Username}'s last process(es): {x}"); }
                }

                string LinkCode = string.IsNullOrEmpty(JobID) ? string.Empty : Regex.Match(JobID, "privateServerLinkCode=(.+)")?.Groups[1]?.Value;
                string AccessCode = JobID;

                if (!string.IsNullOrEmpty(LinkCode))
                {
                    RestRequest request = MakeRequest(string.Format("/games/{0}?privateServerLinkCode={1}", PlaceID, LinkCode), Method.Get).AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", "https://www.roblox.com/games/4924922222/Brookhaven-RP");

                    RestResponse response = await AccountManager.MainClient.ExecuteAsync(request);

                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        if (ParseAccessCode(response, out string Code))
                        {
                            JoinVIP = true;
                            AccessCode = Code;
                        }
                    }
                    else if (response.StatusCode == HttpStatusCode.Redirect) // thx wally (p.s. i hate wally)
                    {
                        request = MakeRequest(string.Format("/games/{0}?privateServerLinkCode={1}", PlaceID, LinkCode), Method.Get).AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", "https://www.roblox.com/games/4924922222/Brookhaven-RP");

                        RestResponse result = await AccountManager.Web13Client.ExecuteAsync(request);

                        if (result.StatusCode == HttpStatusCode.OK)
                        {
                            if (ParseAccessCode(response, out string Code))
                            {
                                JoinVIP = true;
                                AccessCode = Code;
                            }
                        }
                    }
                }

                // A private server link that never turned into an access code would otherwise fall
                // through to the matchmade launch below.
                if (!string.IsNullOrEmpty(LinkCode) && !JoinVIP)
                    return $"ERROR: The private server link could not be turned into an access code for place {PlaceID}, so nothing was launched.\n(GET /games/{PlaceID}?privateServerLinkCode={AuthDebug.Trunc(LinkCode, 80)} - the link may belong to another place, or the private server was deleted.)";

                if (JoinVIP)
                {
                    var request = MakeRequest("/account/settings/private-server-invite-privacy").AddHeader("X-CSRF-TOKEN", Token).AddHeader("Referer", "https://www.roblox.com/my/account");

                    RestResponse result = await AccountManager.MainClient.ExecuteAsync(request);

                    if (result.IsSuccessful && !result.Content.Contains("\"AllUsers\""))
                    {
                        AccountManager.Instance.InvokeIfRequired(() =>
                        {
                            if (Utilities.YesNoPrompt("Roblox Account Manager", "Account Manager has detected your account's privacy settings do not allow you to join private servers.", "Would you like to change this setting to Everyone now?"))
                            {
                                if (!CheckPin(true)) return;

                                var setRequest = MakeRequest("/account/settings/private-server-invite-privacy", Method.Post);

                                setRequest.AddHeader("X-CSRF-TOKEN", Token);
                                setRequest.AddHeader("Referer", "https://www.roblox.com/my/account");
                                setRequest.AddHeader("Content-Type", "application/x-www-form-urlencoded");

                                setRequest.AddParameter("PrivateServerInvitePrivacy", "AllUsers");

                                AccountManager.MainClient.Execute(setRequest);
                            }
                        });
                    }
                }

                // Last line of defence before the client is started: only a private server access code,
                // an explicit job id, or a follow-user launch may reach Roblox. Everything else is
                // resolved through matchmaking, i.e. a public server.
                if (!AllowPublicJoin && !FollowUser && !JoinVIP && !JobGuidRegex.IsMatch(JobID ?? string.Empty))
                    return PublicJoinBlocked($"The resolved launch target ({AuthDebug.Trunc(JobID, 120)}) is not a specific server.", $"Place: {PlaceID}");

                // Multi-launch: the mutex arbiter is rechecked right before launching the
                // client. If RAM started while the game was open and the mutex was not
                // acquired, it is released here and picked up without toggling the setting.
                // If the game is still open, the call changes nothing (same as before).
                try { AccountManager.Instance?.UpdateMultiRoblox(); } catch { }

                double LaunchTime = Math.Floor((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds * 1000);

                if (AccountManager.UseOldJoin)
                {
                    string RPath = @"C:\Program Files (x86)\Roblox\Versions\" + AccountManager.CurrentVersion;

                    if (!Directory.Exists(RPath))
                        RPath = Path.Combine(Environment.GetEnvironmentVariable("LocalAppData"), @"Roblox\Versions\" + AccountManager.CurrentVersion);

                    if (!Directory.Exists(RPath))
                        return "ERROR: Failed to find ROBLOX executable";

                    RPath += @"\RobloxPlayerBeta.exe";

                    AccountManager.Instance.NextAccount();

                    await Task.Run(() =>
                    {
                        ProcessStartInfo Roblox = new ProcessStartInfo(RPath);
                        
                        if (JoinVIP)
                            Roblox.Arguments = string.Format("--app -t {0} -j \"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestPrivateGame&placeId={1}&accessCode={2}&linkCode={3}\"", Ticket, PlaceID, AccessCode, LinkCode);
                        else if (FollowUser)
                            Roblox.Arguments = string.Format("--app -t {0} -j \"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestFollowUser&userId={1}\"", Ticket, PlaceID);
                        else
                            Roblox.Arguments = string.Format("--app -t {0} -j \"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGame{3}&placeId={1}{2}&isPlayTogetherGame=false\"", Ticket, PlaceID, "&gameId=" + JobID, string.IsNullOrEmpty(JobID) ? "" : "Job");

                        // Previously the ProcessStartInfo was built but never started,
                        // so "Old Join" silently reported Success without launching anything.
                        Roblox.UseShellExecute = false;
                        Process.Start(Roblox);
                    });

                    _ = Task.Run(AdjustWindowPosition);

                    return "Success";
                }
                else
                {
                    await Task.Run(() => // prevents roblox launcher hanging our main process
                    {
                        try
                        {
                            ProcessStartInfo LaunchInfo = new ProcessStartInfo();

                            // No +channel: on purpose — empty value resolves to production and re-downloads the client on other channels (e.g. zbeta).
                            if (JoinVIP)
                                LaunchInfo.FileName = $"roblox-player:1+launchmode:play+gameinfo:{Ticket}+launchtime:{LaunchTime}+placelauncherurl:{HttpUtility.UrlEncode($"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestPrivateGame&placeId={PlaceID}&accessCode={AccessCode}&linkCode={LinkCode}")}+browsertrackerid:{BrowserTrackerID}+robloxLocale:en_us+gameLocale:en_us+LaunchExp:InApp";
                            else if (FollowUser)
                                LaunchInfo.FileName = $"roblox-player:1+launchmode:play+gameinfo:{Ticket}+launchtime:{LaunchTime}+placelauncherurl:{HttpUtility.UrlEncode($"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestFollowUser&userId={PlaceID}")}+browsertrackerid:{BrowserTrackerID}+robloxLocale:en_us+gameLocale:en_us+LaunchExp:InApp";
                            else
                                LaunchInfo.FileName = $"roblox-player:1+launchmode:play+gameinfo:{Ticket}+launchtime:{LaunchTime}+placelauncherurl:{HttpUtility.UrlEncode($"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGame{(string.IsNullOrEmpty(JobID) ? "" : "Job")}&browserTrackerId={BrowserTrackerID}&placeId={PlaceID}{(string.IsNullOrEmpty(JobID) ? "" : ("&gameId=" + JobID))}&isPlayTogetherGame=false{(AccountManager.IsTeleport ? "&isTeleport=true" : "")}")}+browsertrackerid:{BrowserTrackerID}+robloxLocale:en_us+gameLocale:en_us+LaunchExp:InApp";
                            Process Launcher = Process.Start(LaunchInfo);
                            
                            Launcher.WaitForExit();

                            AccountManager.Instance.NextAccount();

                            _ = Task.Run(AdjustWindowPosition);
                        }
                        catch (Exception x)
                        {
                            Utilities.InvokeIfRequired(AccountManager.Instance, () => MessageBox.Show($"ОШИБКА: не удалось запустить Roblox. Попробуйте переустановить Roblox.\n\n{x.Message}{x.StackTrace}", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error));
                            AccountManager.Instance.CancelLaunching();
                            AccountManager.Instance.NextAccount();
                        }
                    });

                    return "Success";
                }
            }
            else
            {
                if (IsTransientRobloxError(LastAuthError))
                    return $"ERROR: Temporary error on Roblox's side (HTTP {ExtractStatusCode(LastAuthError)}) - Roblox/Cloudflare infrastructure issue, not your account.\nTry again in a few minutes.\n({AuthDebug.Trunc(LastAuthError, 200)})";

                return "ERROR: Invalid Authentication Ticket, re-add the account or try again\n(Failed to get Authentication Ticket, Roblox has probably signed you out)";
            }
        }

        public async void AdjustWindowPosition()
        {
            if (!RobloxWatcher.RememberWindowPositions)
                return;

            if (!(int.TryParse(GetField("Window_Position_X"), out int PosX) && int.TryParse(GetField("Window_Position_Y"), out int PosY) && int.TryParse(GetField("Window_Width"), out int Width) && int.TryParse(GetField("Window_Height"), out int Height)))
                return;

            bool Found = false;
            DateTime Ends = DateTime.Now.AddSeconds(45);

            while (true)
            {
                await Task.Delay(350);

                foreach (var process in Process.GetProcessesByName("RobloxPlayerBeta").Reverse())
                {
                    if (process.MainWindowHandle == IntPtr.Zero) continue;

                    string CommandLine = process.GetCommandLine();

                    var TrackerMatch = Regex.Match(CommandLine, @"\-b (\d+)");
                    string TrackerID = TrackerMatch.Success ? TrackerMatch.Groups[1].Value : string.Empty;

                    if (TrackerID != BrowserTrackerID) continue;

                    Found = true;

                    MoveWindow(process.MainWindowHandle, PosX, PosY, Width, Height, true);

                    break;
                }

                if (Found) break;

                if (DateTime.Now > Ends) break;
            }
        }

        public string SetServer(long PlaceID, string JobID, out bool Successful)
        {
            Successful = false;

            if (!GetCSRFToken(out string Token)) return $"ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\n{Token}";

            if (string.IsNullOrEmpty(Token))
                return "ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)";

            RestRequest request = MakeRequest("v1/join-game-instance", Method.Post).AddHeader("Content-Type", "application/json").AddJsonBody(new { gameId = JobID, placeId = PlaceID });

            RestResponse response = AccountManager.GameJoinClient.Execute(request);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                Successful = true;
                return Regex.IsMatch(response.Content, "\"joinScriptUrl\":[%s+]?null") ? response.Content : "Success";
            }
            else
                return $"Failed {response.StatusCode}: {response.Content} {response.ErrorMessage}";
        }

        public bool SendFriendRequest(string Username)
        {
            if (!AccountManager.GetUserID(Username, out long UserId, out _)) return false;
            if (!GetCSRFToken(out string Token)) return false;

            RestRequest friendRequest = MakeRequest($"/v1/users/{UserId}/request-friendship", Method.Post).AddHeader("X-CSRF-TOKEN", Token);

            RestResponse friendResponse = AccountManager.FriendsClient.Execute(friendRequest);

            return friendResponse.IsSuccessful && friendResponse.StatusCode == HttpStatusCode.OK;
        }

        public void SetDisplayName(string DisplayName)
        {
            if (!GetCSRFToken(out string Token)) return;

            RestRequest dpRequest = MakeRequest($"/v1/users/{UserID}/display-names", Method.Patch).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { newDisplayName = DisplayName });

            RestResponse dpResponse = AccountManager.UsersClient.Execute(dpRequest);

            if (dpResponse.StatusCode != HttpStatusCode.OK)
                throw new Exception(JObject.Parse(dpResponse.Content)?["errors"]?[0]?["message"].Value<string>() ?? $"Something went wrong\n{dpResponse.StatusCode}: {dpResponse.Content}");
        }

        public void SetAvatar(string AvatarJSONData)
        {
            if (string.IsNullOrEmpty(AvatarJSONData)) return;
            if (!AvatarJSONData.TryParseJson(out JObject Avatar)) return;
            if (Avatar == null) return;
            if (!GetCSRFToken(out string Token)) return;

            RestRequest request;

            if (Avatar.ContainsKey("playerAvatarType"))
            {
                request = MakeRequest("v1/avatar/set-player-avatar-type", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { playerAvatarType = Avatar["playerAvatarType"].Value<string>() });

                AccountManager.AvatarClient.Execute(request);
            }

            JToken ScaleObject = Avatar.ContainsKey("scales") ? Avatar["scales"] : (Avatar.ContainsKey("scale") ? Avatar["scale"] : null);

            if (ScaleObject != null)
            {
                request = MakeRequest("v1/avatar/set-scales", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(ScaleObject.ToString());

                AccountManager.AvatarClient.Execute(request);
            }

            if (Avatar.ContainsKey("bodyColors"))
            {
                request = MakeRequest("v1/avatar/set-body-colors", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(Avatar["bodyColors"].ToString());

                AccountManager.AvatarClient.Execute(request);
            }

            if (Avatar.ContainsKey("assets"))
            {
                request = MakeRequest("v2/avatar/set-wearing-assets", Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody($"{{\"assets\":{Avatar["assets"]}}}");

                RestResponse Response = AccountManager.AvatarClient.Execute(request);

                if (Response.IsSuccessful)
                {
                    var ResponseJson = JObject.Parse(Response.Content);

                    if (ResponseJson.ContainsKey("invalidAssetIds"))
                        AccountManager.Instance.InvokeIfRequired(() => new MissingAssets(this, ResponseJson["invalidAssetIds"].Select(asset => asset.Value<long>()).ToArray()).Show());
                }
            }
        }

        public async Task<bool> QuickLogIn(string Code)
        {
            if (string.IsNullOrEmpty(Code) || Code.Length != 6) return false;
            if (!GetCSRFToken(out string Token)) return false;

            using var API = new RestClient("https://apis.roblox.com/");
            var Response = await API.PostAsync(MakeRequest("auth-token-service/v1/login/enterCode").AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { code = Code }));

            if (Response.IsSuccessful && Response.Content.TryParseJson(out dynamic Info))
                if (Utilities.YesNoPrompt("Быстрый вход", "Please confirm you are logging in with this device", $"Device: {Info?.deviceInfo ?? "Unknown"}\nLocation: {Info?.location ?? "Unknown"}"))
                    return (await API.PostAsync(MakeRequest("auth-token-service/v1/login/validateCode").AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new { code = Code }))).IsSuccessful;

            return false;
        }

        public string GetField(string Name) => Fields.ContainsKey(Name) ? Fields[Name] : string.Empty;
        public void SetField(string Name, string Value) { Fields[Name] = Value; AccountManager.SaveAccounts(); }
        public void RemoveField(string Name) { Fields.Remove(Name); AccountManager.SaveAccounts(); }
    }

    public class AccountJson
    {
        public long UserId { get; set; }
        public string Name { get; set; }
        public string DisplayName { get; set; }
        public string UserEmail { get; set; }
        public bool IsEmailVerified { get; set; }
        public int AgeBracket { get; set; }
        public bool UserAbove13 { get; set; }
    }

    internal static class AuthDebug
    {
        private static readonly object Lock = new object();
        private static readonly string Path = System.IO.Path.Combine(System.Environment.CurrentDirectory, "authdebug.log");

        public static void Log(string Message)
        {
            try
            {
                lock (Lock)
                    System.IO.File.AppendAllText(Path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + Message + "\r\n");
            }
            catch { }
        }

        public static string Tail8(string Value)
        {
            if (string.IsNullOrEmpty(Value)) return "<null/empty>";

            return Value.Length <= 8 ? Value : "..." + Value.Substring(Value.Length - 8);
        }

        public static string Trunc(string Value, int Max)
        {
            if (string.IsNullOrEmpty(Value)) return "";

            return Value.Length <= Max ? Value : Value.Substring(0, Max) + "...";
        }

        public static string Headers(RestResponse Response)
        {
            if (Response == null) return "<null>";

            // The headers list can be null on its own (dropped connection, response without
            // a body). Selecting over null crashed the whole process (FATAL
            // ArgumentNullException in GetCSRFToken -> CheckPin -> LogOutOfOtherSessions).
            if (Response.Headers == null) return "<no headers>";

            // Mask credential-bearing headers: the authdebug log used to contain full
            // .ROBLOSECURITY cookies and rbx-authentication-ticket values in plaintext,
            // defeating the AccountData.json encryption.
            return string.Join(" | ", Response.Headers.Select(h =>
            {
                string N = h.Name ?? "";
                if (N.StartsWith("Set-Cookie", StringComparison.OrdinalIgnoreCase) ||
                    N.StartsWith("rbx-authentication-ticket", StringComparison.OrdinalIgnoreCase))
                    return N + "=***";

                string V = h.Value ?? "";

                if (V.Contains(".ROBLOSECURITY=") && V.Split(';').Any(p => p.Trim().StartsWith(".ROBLOSECURITY=")))
                    V = V.Substring(0, V.IndexOf(".ROBLOSECURITY=") + ".ROBLOSECURITY=".Length) + "***";

                return h.Name + "=" + V;
            }));
        }
    }
}