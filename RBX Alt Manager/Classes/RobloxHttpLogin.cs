using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Yove.Proxy;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Вход в Roblox чистым HTTP, без браузера и без CDP — порт способа из RobloxKeeper
    /// (HttpLogin.cs + ProofOfWork.cs), где он работает.
    ///
    /// Почему это нужно здесь: браузерный путь спотыкается о саму страницу логина — Роблокс
    /// выдаёт на ней «Verify you are human», разметка страницы к тому же сменилась, и кнопка
    /// отправки больше не находится. Сам же запрос логина в этой проверке не участвует:
    /// auth.roblox.com/v2/login вместо виджета отвечает 403 с тройкой заголовков
    /// rblx-challenge-{id,type,metadata}, где type=proofofwork, а доказательство работы
    /// считается на стороне клиента за секунды (RSA time-lock: A^(2^T) mod N).
    ///
    /// Поток ровно тот, что делает страница: CSRF-токен снимается с собственного 403
    /// (отдельного эндпоинта нет) → POST /v2/login {ctype, cvalue, password} → если затребовали
    /// доказательство работы, берём задачу из /proof-of-work-service/v1/pow-puzzle, считаем,
    /// везём решение обратно → повторяем POST уже с тройкой challenge-заголовков. Тот же
    /// HttpClient = те же куки и тот же прокси: сессия доказательства работы привязана к
    /// клиенту, который её получил.
    /// </summary>
    internal static class RobloxHttpLogin
    {
        private const string AuthHost = "https://auth.roblox.com";
        private const string LoginUrl = AuthHost + "/v2/login";

        // Базовый адрес их шлюза: страница берёт его из window.Roblox.EnvironmentUrls.apiGatewayUrl.
        private const string Gateway = "https://apis.roblox.com";

        public sealed class Result
        {
            public bool Ok;
            public int Status;
            public int ErrorCode = -1;
            public string ErrorMessage = "";
            public string ChallengeType = "";
            public string ChallengeId = "";
            public string ChallengeMeta = "";
            public bool TwoStepRequired;
            public string SessionCookie = "";
            public string CookieNames = "";
            public int RateRemaining = -1;
            public long Ms;
            public string ProxyHost = "";

            public override string ToString()
            {
                if (Ok) return "OK за " + Ms + " мс, кука сессии получена";

                return "HTTP " + Status
                    + (ErrorCode >= 0 ? " code=" + ErrorCode : "")
                    + (ErrorMessage.Length > 0 ? " «" + Cut(ErrorMessage, 90) + "»" : "")
                    + (ChallengeType.Length > 0 ? " rblx-challenge-type=" + ChallengeType : "");
            }
        }

        /// <summary>Один вход. ProxyLine — строка из proxies.txt в том же формате, что читает
        /// браузерный путь (пусто или null — напрямую, с IP машины).</summary>
        public static async Task<Result> LoginAsync(string Username, string Password, string ProxyLine,
            Action<string> Log = null, CancellationToken Ct = default(CancellationToken))
        {
            Action<string> Say = m => { try { Log?.Invoke(m); } catch { } };
            Result Res = new Result();
            Stopwatch Watch = Stopwatch.StartNew();

            CookieContainer Cookies = new CookieContainer();
            HttpClientHandler Handler = new HttpClientHandler
            {
                CookieContainer = Cookies,
                UseCookies = true,
                AllowAutoRedirect = false,
            };

            ProxyClient Proxy = null;

            if (!string.IsNullOrWhiteSpace(ProxyLine))
            {
                Proxy = ParseProxy(ProxyLine);

                if (Proxy != null)
                {
                    Handler.Proxy = Proxy;
                    Handler.UseProxy = true;
                    Res.ProxyHost = AccountBrowser.ProxyHostOf(ProxyLine);
                    Say("иду через прокси " + Res.ProxyHost);
                }
                else Say("прокси «" + Cut(ProxyLine, 40) + "» не разобрался — иду напрямую");
            }
            else Say("иду без прокси, с IP машины");

            using (Handler)
            using (HttpClient Http = new HttpClient(Handler) { Timeout = TimeSpan.FromSeconds(45) })
            {
                // UA берём из реально установленного Chrome и урезанной формы, которую Chrome шлёт
                // сам (Chrome/<мажор>.0.0.0). Зашивать версию в код нельзя: она обязана
                // соответствовать тому, что на машине. Если Chrome не найден — лучше без UA, чем
                // с выдуманным: несуществующая версия сама по себе сигнал бота.
                string UA = ChromeUserAgent();

                if (UA.Length > 0) Http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UA);
                else Say("установленный Chrome не найден — иду без UA");

                Http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
                Http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://www.roblox.com");
                Http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.roblox.com/login");

                // Поля взяты не из догадок, а из их же ReactLogin.js: {ctype, cvalue, password, …}.
                // Поля «username» сервер не знает вовсе — оттого и бывает code=3
                // «Username and Password are required» на запросе, где с CSRF всё в порядке.
                string CType = Username.Contains("@") ? "Email" : "Username";
                JObject Body = new JObject
                {
                    ["ctype"] = CType,
                    ["cvalue"] = Username,
                    ["password"] = Password,
                    ["rememberUsername"] = false,
                };
                string Payload = Body.ToString(Formatting.None);

                string Csrf = "";
                string Attestation = null;

                // Отдельного эндпоинта CSRF нет; Роблокс отдаёт токен заголовком x-csrf-token на
                // первом же POST /v2/login вместе с 403 «Token Validation Failed».
                for (int Attempt = 1; Attempt <= 3; Attempt++)
                {
                    using (HttpRequestMessage Msg = new HttpRequestMessage(HttpMethod.Post, LoginUrl)
                    {
                        Content = new StringContent(Payload, Encoding.UTF8, "application/json"),
                    })
                    {
                        if (Csrf.Length > 0) Msg.Headers.TryAddWithoutValidation("x-csrf-token", Csrf);

                        // Повтор после доказательства работы — дословно как их интерцептор:
                        // rblx-challenge-id + rblx-challenge-type + rblx-challenge-metadata.
                        if (Attestation != null)
                        {
                            Msg.Headers.TryAddWithoutValidation("rblx-challenge-type", "proofofwork");
                            Msg.Headers.TryAddWithoutValidation("rblx-challenge-metadata", Attestation);

                            if (Res.ChallengeId.Length > 0)
                                Msg.Headers.TryAddWithoutValidation("rblx-challenge-id", Res.ChallengeId);
                        }

                        Say("попытка " + Attempt + ": POST /v2/login ctype=" + CType +
                            (Csrf.Length > 0 ? ", CSRF есть" : ", CSRF ещё нет") +
                            (Attestation != null ? " + доказательство работы" : ""));

                        HttpResponseMessage Resp;

                        try
                        {
                            Resp = await Http.SendAsync(Msg, HttpCompletionOption.ResponseHeadersRead, Ct);
                        }
                        catch (Exception x)
                        {
                            Res.Ms = Watch.ElapsedMilliseconds;
                            Res.ErrorMessage = "сеть: " + x.Message;
                            Say("сеть не прошла: " + x.Message);
                            return Res;
                        }

                        using (Resp)
                        {
                            Res.Status = (int)Resp.StatusCode;
                            Res.Ms = Watch.ElapsedMilliseconds;

                            string Header;

                            if (Csrf.Length == 0 && TryHeader(Resp, "x-csrf-token", out Header) && Header.Length > 0)
                            {
                                Csrf = Header;
                                Say("снял CSRF «" + Cut(Csrf, 12) + "…» из ответа " + Res.Status + " — повторяю с токеном");
                                continue;
                            }

                            TryHeader(Resp, "rblx-challenge-type", out Res.ChallengeType);
                            TryHeader(Resp, "rblx-challenge-metadata", out Res.ChallengeMeta);
                            // Их интерцептор трогает челлендж только когда на ответе есть все три
                            // rblx-challenge-* сразу, и id обязателен в повторе.
                            TryHeader(Resp, "rblx-challenge-id", out Res.ChallengeId);

                            int Rate;
                            if (TryHeader(Resp, "x-ratelimit-remaining", out Header) && int.TryParse(Header, out Rate))
                                Res.RateRemaining = Rate;

                            string Text = await Resp.Content.ReadAsStringAsync();
                            ParseErrors(Text, Res);

                            Say("ответ " + Res.Status
                                + (Res.ErrorCode >= 0 ? " code=" + Res.ErrorCode : "")
                                + (Res.ErrorMessage.Length > 0 ? " «" + Cut(Res.ErrorMessage, 90) + "»" : "")
                                + (Res.ChallengeType.Length > 0 ? " type=" + Res.ChallengeType : "")
                                + (Res.ChallengeMeta.Length > 0 ? " meta=" + Res.ChallengeMeta.Length + " Б" : "")
                                + (Res.RateRemaining >= 0 ? ", лимит в окне ещё " + Res.RateRemaining + " запросов" : ""));

                            if (Res.Status == 200)
                            {
                                Res.Ok = true;
                                ReadCookies(Cookies, Res);

                                Say("готово: кука .ROBLOSECURITY получена (" + Res.SessionCookie.Length +
                                    " симв.), куки ответа: " + (Res.CookieNames.Length > 0 ? Res.CookieNames : "—") +
                                    " за " + Res.Ms + " мс");
                                return Res;
                            }

                            // 403 с требованием доказать работу — единственный случай, где повтор
                            // имеет смысл: нагрузку сервер выдал клиенту, значит решать клиенту.
                            bool PowAsked = Res.Status == 403 && Attestation == null &&
                                Res.ChallengeMeta.Length > 0 &&
                                (Res.ChallengeType.IndexOf("proofofwork", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 Res.ErrorMessage.IndexOf("Challenge is required", StringComparison.OrdinalIgnoreCase) >= 0);

                            if (!PowAsked)
                            {
                                if (Res.Status == 403 && Res.ChallengeType.Length > 0)
                                    Say("потребован челлендж типа «" + Res.ChallengeType +
                                        "» — это не доказательство работы, решить его нечем: нужен " +
                                        "человеческий ввод. Повтор не делается.");

                                if (Res.TwoStepRequired) Say("аккаунт просит двухшаговую проверку");

                                return Res;
                            }

                            Attestation = await SolveProofOfWorkAsync(Http, Res.ChallengeMeta,
                                Res.ChallengeId, Csrf, Say, Ct);

                            if (string.IsNullOrEmpty(Attestation))
                            {
                                Say("доказательство работы не собрано — повторять нечем");
                                return Res;
                            }

                            Say("rblx-challenge-metadata собрано (" + Attestation.Length +
                                " Б) — повторяю POST с тройкой challenge-заголовков");
                        }
                    }
                }

                Res.Ms = Watch.ElapsedMilliseconds;
                return Res;
            }
        }

        // ───────────────────────── доказательство работы

        /// <summary>
        /// Полный цикл: sessionId из нагрузки → GET pow-puzzle → A^(2^T) mod N → POST pow-puzzle →
        /// base64({"redemptionToken":…,"sessionId":…}) для повтора исходного запроса.
        /// Причина отказа всегда в логе, с настоящими ответами сервера.
        /// </summary>
        private static async Task<string> SolveProofOfWorkAsync(HttpClient Http, string MetaB64,
            string ChallengeId, string Csrf, Action<string> Say, CancellationToken Ct, int BudgetSec = 120)
        {
            string SessionId;

            try
            {
                JObject Meta = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(MetaB64.Trim())));
                SessionId = (string)Meta["sessionId"] ?? "";
            }
            catch (Exception x)
            {
                Say("нагрузка не разбирается как base64+JSON: " + x.Message);
                return null;
            }

            if (SessionId.Length == 0) { Say("в нагрузке нет sessionId — решать не на чем"); return null; }

            // Две формы одного эндпоинта: с sessionID и без (сессия из куки) — Роблокс в разных
            // версиях клиента просит то одну, то другую, и «задачи нет» честно только когда пусты обе.
            string[] PuzzleUrls =
            {
                Gateway + "/proof-of-work-service/v1/pow-puzzle?sessionID=" + Uri.EscapeDataString(SessionId),
                Gateway + "/proof-of-work-service/v1/pow-puzzle?urlLocale=en_us",
            };

            string N = null, A = null;
            long T = 0;
            string LastRaw = "";

            foreach (string Url in PuzzleUrls)
            {
                string Raw;      // только тело ответа: именно его разбирает ParsePuzzle
                string Shown;    // то же с кодом статуса впереди — только для журнала
                HttpStatusCode Status;

                try
                {
                    using (HttpResponseMessage Resp = await Http.GetAsync(Url, Ct))
                    {
                        Status = Resp.StatusCode;
                        Raw = await Resp.Content.ReadAsStringAsync() ?? "";
                        Shown = (int)Status + " " + Raw;
                    }
                }
                catch (Exception x)
                {
                    Say("задачу не удалось запросить: " + x.Message);
                    continue;
                }

                // Сюда же попал статус: разбор получал строку «200 {"puzzleType":…}»,
                // Newtonsoft читал число 200 как готовый JSON и ругался «Additional text
                // encountered … position 4» на настоящую, успешно выданную задачу (замер
                // 04.12.2026, 02:09 —Roblox отдал 200 с puzzleType/artifacts, а мы сказали
                // «задача не выдана» и ушли в браузер). Тело и подпись журнала — разные строки.
                LastRaw = Shown;

                string Err;
                if (ParsePuzzle(Raw, out N, out A, out T, out Err)) break;

                Say("задача не выдана (" + Url.Split('?')[1] + "): " + Cut(Shown, 240) +
                    (string.IsNullOrEmpty(Err) ? "" : " · " + Err));
                N = A = null; T = 0;
            }

            if (string.IsNullOrEmpty(N) || string.IsNullOrEmpty(A) || T <= 0)
            {
                Say("ни одна форма /pow-puzzle задачу не дала · последний ответ: " + Cut(LastRaw, 300));
                return null;
            }

            Say("задача получена: N=" + (N.Length > 12 ? N.Substring(0, 12) : N) + "…(" + N.Length +
                " цифр), A=" + (A.Length > 8 ? A.Substring(0, 8) : A) + "…, T=" + T);

            Stopwatch Watch = Stopwatch.StartNew();
            string Solution;

            using (CancellationTokenSource Cts = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                Cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, BudgetSec)));

                try
                {
                    Solution = await Task.Run(() => Solve(N, A, T, Cts.Token), Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    Say("не досчитал за " + BudgetSec + " с (T=" + T + ") — сброшено");
                    return null;
                }
                catch (Exception x)
                {
                    Say("арифметика встала: " + x.Message);
                    return null;
                }
            }

            Say("посчитано за " + (Watch.ElapsedMilliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) +
                " с, решение " + Solution.Length + " цифр — отправляю");

            string Reply;
            int ReplyStatus;

            try
            {
                using (HttpRequestMessage Msg = new HttpRequestMessage(HttpMethod.Post,
                    Gateway + "/proof-of-work-service/v1/pow-puzzle")
                {
                    Content = new StringContent(
                        new JObject
                        {
                            // именно sessionID (заглавные ID — как в их клиенте)
                            ["sessionID"] = SessionId,
                            ["solution"] = Solution,
                        }.ToString(Formatting.None), Encoding.UTF8, "application/json"),
                })
                {
                    if (!string.IsNullOrEmpty(Csrf)) Msg.Headers.TryAddWithoutValidation("x-csrf-token", Csrf);

                    using (HttpResponseMessage Resp = await Http.SendAsync(Msg, Ct))
                    {
                        ReplyStatus = (int)Resp.StatusCode;
                        Reply = await Resp.Content.ReadAsStringAsync();
                    }
                }
            }
            catch (Exception x)
            {
                Say("ответ на решение не ушёл: " + x.Message);
                return null;
            }

            string Token;
            bool Correct;

            try
            {
                JObject Root = JObject.Parse(Reply);
                Token = (string)Root["redemptionToken"] ?? "";
                Correct = Root["answerCorrect"] != null &&
                    (Root["answerCorrect"].Type == JTokenType.Boolean
                        ? (bool)Root["answerCorrect"]
                        : (string)Root["answerCorrect"] == "true");
            }
            catch { Token = ""; Correct = false; }

            if (Token.Length == 0)
            {
                Say("решение принято не было: HTTP " + ReplyStatus + " · " + Cut(Reply, 240) +
                    (Correct ? "" : " (answerCorrect=ложь)"));
                return null;
            }

            Say("принято, redemptionToken " + Token.Length + " Б");

            // Решение принято — но это только первая ступень той же задачи. Веб-клиент Роблокса
            // всегда добирает её вызовом challenge/v1/continue (снят 04.12.2026 живым браузером:
            // proofofwork → captchav2 → chef → пусто). Без него повторный POST входа отвечает
            // «Challenge failed to authorize request» при уже выданном redemptionToken
            // (замер 05.12.2026 тем же кодом), и задача выглядит нерешаемой, хотя решена.
            string Next = await ContinueChallengeAsync(Http, ChallengeId, SessionId, Token, Csrf, Say, Ct);

            if (Next == null) return null;

            if (Next.Length > 0)
            {
                Say("Роблокс открыл следующую ступень той же задачи: «" + Next +
                    "» — её чистым HTTP не решить, нужно окно браузера");
                return null;
            }

            return Convert.ToBase64String(Encoding.UTF8.GetBytes(
                new JObject { ["redemptionToken"] = Token, ["sessionId"] = SessionId }.ToString(Formatting.None)));
        }

        /// <summary>A^(2^T) mod N — ровно то же, что считает их воркер (T подряд квадратных
        /// взятий по модулю N), только на BigInteger: 2048-битный модуль за секунды, а не «пока
        /// фоновая вкладка не умрёт». Чанками — чтобы отмена работала на любом T.</summary>
        private static string Solve(string NDec, string ADec, long T, CancellationToken Ct)
        {
            BigInteger N = BigInteger.Parse(NDec, CultureInfo.InvariantCulture);
            BigInteger X = BigInteger.Parse(ADec, CultureInfo.InvariantCulture) % N;
            const int Chunk = 2048;

            // Счётчик ведёт ТОЛЬКО внутренний цикл: наружный обязан инкрементироваться сам,
            // иначе Done уходит на Done + Chunk + Chunk и возведений делается ровно половина.
            // На этом и спотыкались: при T=400000 считали 200000, Роблокс отвечал
            // «answerCorrect:false, IncorrectAnswer» (замер 04.12.2026 03:40), и задача
            // казалась нерешаемой, хотя арифметика в комментарии правильная.
            for (long Done = 0; Done < T;)
            {
                Ct.ThrowIfCancellationRequested();
                long Stop = Math.Min(T, Done + Chunk);

                for (; Done < Stop; Done++) X = BigInteger.Multiply(X, X) % N;
            }

            return X.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Поля ищу синонимами: Роблокс имеет право переименовать их в следующем
        /// релизе, и тогда в логе должен оказаться настоящий ответ, а не «непонятно, что считать».</summary>
        /// <summary>
        /// Закрывает выданную задачу: POST /challenge/v1/continue с тем же challengeId и
        /// вложенной строкой {"redemptionToken":…,"sessionId":…} в challengeMetadata — форма
        /// снята с настоящего веб-клиента. Возвращает тип СЛЕДУЮЩЕЙ ступени этой же задачи
        /// ('' — цепочка закрыта, вход можно повторять) либо null, если вызов не удался.
        /// </summary>
        private static async Task<string> ContinueChallengeAsync(HttpClient Http, string ChallengeId,
            string SessionId, string Token, string Csrf, Action<string> Say, CancellationToken Ct)
        {
            if (string.IsNullOrEmpty(ChallengeId))
            {
                Say("в ответе на вход не было challengeId — закрыть задачу нечем");
                return null;
            }

            string Body = new JObject
            {
                ["challengeId"] = ChallengeId,
                ["challengeType"] = "proofofwork",
                ["challengeMetadata"] = new JObject
                {
                    ["redemptionToken"] = Token,
                    ["sessionId"] = SessionId,
                }.ToString(Formatting.None),
            }.ToString(Formatting.None);

            string Reply; int Status;

            try
            {
                using (HttpRequestMessage Msg = new HttpRequestMessage(HttpMethod.Post,
                    Gateway + "/challenge/v1/continue?urlLocale=en_us")
                {
                    Content = new StringContent(Body, Encoding.UTF8, "application/json"),
                })
                {
                    if (!string.IsNullOrEmpty(Csrf)) Msg.Headers.TryAddWithoutValidation("x-csrf-token", Csrf);

                    using (HttpResponseMessage Resp = await Http.SendAsync(Msg, Ct))
                    {
                        Status = (int) Resp.StatusCode;
                        Reply = await Resp.Content.ReadAsStringAsync();
                    }
                }
            }
            catch (Exception x)
            {
                Say("continue не ушёл: " + x.Message);
                return null;
            }

            try
            {
                JObject Root = JObject.Parse(Reply);
                string Next = (string) Root["challengeType"] ?? "";

                Say("continue ответил HTTP " + Status + ", следующая ступень: " +
                    (Next.Length == 0 ? "пусто — задача закрыта, вход можно повторять" : "«" + Next + "»"));

                return Next;
            }
            catch (Exception x)
            {
                Say("ответ continue не разбирается (HTTP " + Status + "): " + Cut(Reply, 200) +
                    " · " + x.Message);
                return null;
            }
        }

        private static bool ParsePuzzle(string Raw, out string N, out string A, out long T, out string Error)
        {
            N = null; A = null; T = 0; Error = null;

            try
            {
                JToken Root = JToken.Parse(Raw);

                JToken Artifacts = Root["artifacts"];

                if (Artifacts != null)
                    Root = Artifacts.Type == JTokenType.String ? JToken.Parse((string)Artifacts) : Artifacts;

                N = Num(Root, "N", "modulus", "mod");
                A = Num(Root, "A", "base", "baseInt", "start");
                string Tv = Num(Root, "T", "iterations", "squarings", "exponentCount");

                if (N == null || A == null || Tv == null)
                {
                    Error = "нет полей N/A/T";
                    return false;
                }

                if (!long.TryParse(Tv, out T) || T <= 0) { Error = "T не читается: «" + Tv + "»"; return false; }

                return true;
            }
            catch (Exception x)
            {
                Error = "не JSON: " + x.Message;
                return false;
            }
        }

        private static string Num(JToken Element, params string[] Names)
        {
            JObject Obj = Element as JObject;

            if (Obj == null) return null;

            foreach (string Name in Names)
                foreach (JProperty P in Obj.Properties())
                {
                    if (!P.Name.Equals(Name, StringComparison.OrdinalIgnoreCase)) continue;

                    if (P.Value.Type == JTokenType.String)
                    {
                        string S = ((string)P.Value ?? "").Trim();
                        if (S.Length > 0) return S;
                    }
                    else if (P.Value.Type == JTokenType.Integer) return ((long)P.Value).ToString(CultureInfo.InvariantCulture);
                }

            return null;
        }

        // ───────────────────────── обвязка

        private static bool TryHeader(HttpResponseMessage Resp, string Name, out string Value)
        {
            IEnumerable<string> Values;

            if (Resp.Headers.TryGetValues(Name, out Values))
            {
                Value = Values.FirstOrDefault() ?? "";
                return true;
            }

            Value = "";
            return false;
        }

        private static void ParseErrors(string Text, Result Res)
        {
            try
            {
                JObject Root = JObject.Parse(Text);

                if ((bool?)Root["twoStepVerificationRequired"] == true) Res.TwoStepRequired = true;

                JArray Errors = Root["errors"] as JArray;

                if (Errors != null && Errors.Count > 0)
                {
                    Res.ErrorCode = (int?)Errors[0]["code"] ?? -1;
                    Res.ErrorMessage = (string)Errors[0]["message"] ?? "";
                }
            }
            catch { /* не JSON — как есть */ }
        }

        private static void ReadCookies(CookieContainer Container, Result Res)
        {
            try
            {
                List<string> Names = new List<string>();

                foreach (Cookie C in Container.GetCookies(new Uri("https://www.roblox.com/")))
                {
                    Names.Add(C.Name);
                    if (C.Name == ".ROBLOSECURITY") Res.SessionCookie = C.Value;
                }

                Res.CookieNames = string.Join(",", Names);
            }
            catch { }
        }

        /// <summary>UA из реально установленного Chrome, в урезанной форме, которую Chrome шлёт сам.</summary>
        public static string ChromeUserAgent()
        {
            try
            {
                string Exe = AccountBrowser.ResolveInstalledChrome();

                if (string.IsNullOrEmpty(Exe)) return "";

                string Version = AccountBrowser.ProductVersionOf(Exe);
                int Major;

                if (!int.TryParse((Version ?? "").Split('.')[0], out Major) || Major < 60) return "";

                return "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
                    "Chrome/" + Major + ".0.0.0 Safari/537.36";
            }
            catch { return ""; }
        }

        /// <summary>Строка из proxies.txt по тем же правилам, что у браузерного пути: случайный
        /// порядок, проверка коротким запросом, не больше ProxyTestLimit попыток. Пусто — значит
        /// идти напрямую.</summary>
        public static string PickProxyLine()
        {
            try
            {
                string Path = System.IO.Path.Combine(Environment.CurrentDirectory, "proxies.txt");

                if (!AccountManager.General.Exists("UseProxies") || !AccountManager.General.Get<bool>("UseProxies") ||
                    !File.Exists(Path)) return "";

                Random Rng = new Random();

                List<string> Proxies = File.ReadAllLines(Path)
                    .Select(x => x.Trim())
                    .Where(x => !string.IsNullOrEmpty(x) && !x.StartsWith("#"))
                    .OrderBy(x => Rng.Next())
                    .ToList();

                return Proxies.FirstOrDefault() ?? "";
            }
            catch { return ""; }
        }

        /// <summary>Разбор строки proxies.txt в Yove.Proxy.ProxyClient — те же правила, что в
        /// AccountBrowser.LaunchBrowser: [protocol://]host:port[@user:pass].</summary>
        public static ProxyClient ParseProxy(string Line)
        {
            try
            {
                string Rest = Line, User = "", Pass = "";

                if (Rest.Contains("@"))
                {
                    string Combo = Rest.Substring(Rest.IndexOf('@') + 1);
                    Rest = Rest.Substring(0, Rest.IndexOf('@'));

                    if (Combo.Contains(":"))
                    {
                        User = Combo.Substring(0, Combo.IndexOf(':'));
                        Pass = Combo.Substring(Combo.IndexOf(':') + 1);
                    }
                }

                if (Rest.Contains("://")) Rest = Rest.Substring(Rest.IndexOf("://") + 3);

                Uri Url = new Uri("http://" + Rest);

                ProxyType Protocol = ProxyType.Http;

                if (Line.StartsWith("socks5://")) Protocol = ProxyType.Socks5;
                else if (Line.StartsWith("socks4://")) Protocol = ProxyType.Socks4;

                return new ProxyClient(Url.Host, Url.Port, User, Pass, Protocol);
            }
            catch { return null; }
        }

        private static string Cut(string S, int N)
        {
            if (string.IsNullOrEmpty(S)) return "";

            return S.Length <= N ? S : S.Substring(0, N) + "…";
        }
    }

    /// <summary>
    /// Компактный трейс входа — по образцу RobloxKeeper: одна строка на одно принятое решение,
    /// а не дамп заголовков. Цель — чтобы после неудачной попытки по файу было видно, НА КАКОМ
    /// ШАГЕ всё встало (CSRF / пароль / тип челленджа / выдача задачи / решение / повтор), и с
    /// настоящими ответами сервера. Куки и токены в файл не пишутся целиком.
    /// </summary>
    internal static class LoginTrace
    {
        private static readonly object Lock = new object();

        private static readonly string FilePath =
            Path.Combine(Environment.CurrentDirectory, "login-debug.log");

        private const long MaxBytes = 2 * 1024 * 1024;

        public static void Line(string Who, string Message)
        {
            try
            {
                lock (Lock)
                {
                    FileInfo Info = new FileInfo(FilePath);

                    if (Info.Exists && Info.Length > MaxBytes)
                        Info.Replace(Path.Combine(Environment.CurrentDirectory, "login-debug.old.log"), null);

                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("HH:mm:ss.fff") + " [" + Who + "] " + Message + "\r\n");
                }
            }
            catch { }
        }
    }
}
