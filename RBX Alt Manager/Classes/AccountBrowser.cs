using CefSharp;
using CefSharp.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PuppeteerExtraSharp;
using PuppeteerExtraSharp.Plugins.ExtraStealth;
using PuppeteerSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Diagnostics;
using Microsoft.Win32;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using WebSocketSharp;
using Yove.Proxy;

namespace RBX_Alt_Manager.Classes
{
    internal class AccountBrowser
    {
        public static BrowserFetcher Fetcher = new BrowserFetcher(SupportedBrowser.Chrome);

        private static Dictionary<int, Vector2> ScreenGrid;

        private readonly Dictionary<string, string> Images = new Dictionary<string, string>();
        private readonly HashSet<string> Solved = new HashSet<string>();
        private ProxyClient Proxy = null;
        private string Password;

        public Browser browser;
        public Page page;
        public Vector2 Size = new Vector2(880, 740), Position;
        public int Index = -1;
        // Интерактивный путь (человек нажал «Добавить») или автоматический (список, планировщик).
        // Отказ Роблокса показываем только интерактивному; в пакетном наборе аккаунтов всё уходит в журнал.
        public bool Interactive;
        // Профиль, на котором поднялся браузер: Chrome на Windows держит профиль мьютексом,
        // второй запуск на том же профиле умирает с "Failed to launch browser!".
        public string ActiveProfile;
        // Хост прокси, через который пошёл этот браузер (для журнала пар IP+профиль).
        public string ActiveProxyHost;

        // Автоклик по капче выключен по умолчанию (AutoSolveCaptcha в RAMSettings.ini):
        // клики по виджету только множат задачи, а своя proof-of-work Роблокса решается
        // скриптом страницы за секунду.
        private static bool AutoSolveCaptcha
        {
            get
            {
                return AccountManager.General.Exists("AutoSolveCaptcha") &&
                       AccountManager.General.Get<bool>("AutoSolveCaptcha");
            }
        }

        // Виджет кликается не чаще MaxWidgetClicks раз, с паузой WidgetClickSpacingMs.
        private const int MaxWidgetClicks = 2;
        private const int WidgetClickSpacingMs = 20000;
        private const int BurnedProfileLimit = 5;

        // Поля логина на обоих вариантах страницы: старый шаблон с #login-username и новый, где id другие.
        private const string UsernameField = "#login-username, input[name='username'], input[type='text'][id*='username' i]";
        private const string PasswordField = "#login-password, input[name='password'], input[type='password']";

        // Сколько ждём освобождения поля (снятие оверлея) перед кликом. ClickAsync сам скроллит
        // поле в область видимости, и при залоченной прокрутке под оверлеем Роблокса висит до
        // 180 с молча (TimeoutException в ScrollIntoViewIfNeeded) — вот это и есть «заедание».
        private const int FieldWaitMs = 20000;
        private const int PollMs = 700;

        // ---------- журнал попытки входа ----------
        // Каждый проход пишется в два места: log.txt (Program.Logger) и login-debug.log (LoginTrace).
        private string LoginTag = "вход";
        private DateTime LoginStartUtc = DateTime.MinValue;
        private bool SessionSeen;           // сессионная кука появилась — вход состоялся
        private bool AccountAdded;          // аккаунт уже добавлен, второй раз не добавляем
        private readonly HashSet<string> PreLoginSessionCookies = new HashSet<string>();
        private string NetworkChallengeSurface;

        private void BeginLoginTrace(string Username)
        {
            // Один объект AccountBrowser = одна попытка входа; время начала ставится один раз,
            // чтобы записи из Login() и LoginTask были в одной шкале.
            if (LoginStartUtc == DateTime.MinValue) LoginStartUtc = DateTime.UtcNow;

            LoginTag = "вход " + (string.IsNullOrEmpty(Username) ? "без данных (печатают в окне)" : Username);
        }

        /// <summary>Одна строка журнала попытки входа: время с начала попытки + что произошло.</summary>
        private void TraceLogin(string Message)
        {
            // Если попытка не начата (например, закрытие окна для существующего аккаунта) — строка без времени.
            if (LoginStartUtc == DateTime.MinValue)
            {
                LoginTrace.Line(LoginTag, Message);
                return;
            }

            LoginTrace.Line(LoginTag, $"(+{Math.Round((DateTime.UtcNow - LoginStartUtc).TotalSeconds)}с) {Message}");
        }

        // ---------- состояние страницы ----------
        // Своя задача Роблокса — proof-of-work в iframe с srcdoc (URL кадра «about:srcdoc»):
        // по URL кадров и по чужим виджетам (PerimeterX, reCaptcha, Turnstile) она не ищется,
        // а текст задачи в innerText основного документа не попадает.
        // Первый аргумент — селекторы полей через '|'; первым токеном считается сам селектор.
        private const string ScreenStateJs = @"(Args) => {
            const parts = String(Args).split('|');
            const norm = (s) => (s || '').replace(/\s+/g, ' ').trim();
            const box = (e) => { const r = e.getBoundingClientRect(); return { x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.width), h: Math.round(r.height) }; };
            const tagOf = (e) => e ? ((e.tagName || '?').toLowerCase() + (e.id ? '#' + e.id : '') + (e.className && typeof e.className === 'string' ? '.' + norm(e.className).replace(/\s+/g, '.') : '')).slice(0, 70) : '<нет элемента>';
            const out = { url: location.href, variant: 'unknown', locked: getComputedStyle(document.body).overflow === 'hidden', blockers: [], fields: [] };

            const body = norm(document.body ? document.body.innerText : '');
            if (/Username, email, or phone/i.test(body) || document.querySelector('#otp-login-button, #cross-device-login-button')) out.variant = 'new';
            else if (document.querySelector('#login-button') || /Forgot Password or Username/i.test(body)) out.variant = 'classic(quick sign-in)';

            const CHALLENGE = ['iframe[srcdoc]', 'iframe[src*=""apis.roblox.com/challenge""]', 'iframe[src*=""challenge"" i]', '.rbx-challenge-iframe', '#challengeUI', 'div[class*=""challenge"" i][style*=""position: fixed""]'];
            for (const sel of CHALLENGE) {
                let list = [];
                try { list = Array.from(document.querySelectorAll(sel)); } catch (e) { continue; }
                for (const el of list) {
                    const b = box(el);
                    if (b.w < 40 || b.h < 24) continue;
                    out.blockers.push({ what: 'кадр', sel, tag: tagOf(el), box: b, src: String(el.getAttribute('src') || (el.hasAttribute('srcdoc') ? '<srcdoc>' : '')).slice(0, 90), text: norm(el.textContent).slice(0, 50) });
                }
            }

            for (const raw of parts) {
                const sel = raw.split(',')[0].trim();
                if (!sel) continue;
                let el = null;
                try { el = document.querySelector(sel); } catch (e) {}
                if (!el) { out.fields.push({ sel, present: false, inView: false, covered: true, by: '<поля нет>' }); continue; }
                const b = box(el);
                const cx = Math.round(b.x + b.w / 2), cy = Math.round(b.y + b.h / 2);
                let top = null;
                try { top = document.elementFromPoint(cx, cy); } catch (e) {}
                let own = false;
                try { own = !!top && (top === el || el.contains(top) || (top.closest && top.closest(sel) === el)); } catch (e) {}
                out.fields.push({ sel, present: true, box: b, cx, cy, inView: b.w > 2 && b.h > 2 && cx >= 0 && cy >= 0 && cx <= innerWidth && cy <= innerHeight, covered: !own, by: own ? '' : tagOf(top) });
            }
            return JSON.stringify(out);
        }";

        /// <summary>
        /// Снимок страницы входа: вариант страницы, чем закрыта форма, доступность полей.
        /// null — страница не читается (закрылась или переехала).
        /// </summary>
        private async Task<JObject> ScreenStateAsync(Page page, params string[] Selectors)
        {
            try
            {
                string Raw = await page.EvaluateFunctionAsync<string>(ScreenStateJs, string.Join("|", Selectors));
                return string.IsNullOrEmpty(Raw) || Raw == "null" ? null : JObject.Parse(Raw);
            }
            catch { return null; }
        }

        private static string DescribeScreenState(JObject S)
        {
            if (S == null) return "<страница не читается>";

            return $"{S.Value<string>("url")} вариант={S.Value<string>("variant")} прокрутка_lock={S.Value<bool>("locked")}" +
                   $" блокеры={S["blockers"]?.ToString(Formatting.None) ?? "[]"}";
        }

        /// <summary>
        /// Точка поля для клика мышью: поле в области видимости и ничем не перекрыто.
        /// Если поле уехало за экран без оверлея — подводим сами через scrollIntoView.
        /// Ждём не больше BudgetMs, по истечении пишем, что мешает клику.
        /// </summary>
        private async Task<JObject> FieldPointAsync(Page page, string Selector, int BudgetMs)
        {
            string Primary = Selector.Split(',')[0].Trim();
            int Waited = 0;
            string Last = null;
            bool Scrolled = false;

            while (true)
            {
                JObject S = await ScreenStateAsync(page, Primary, "#login-button");
                JObject F = S?["fields"]?.OfType<JObject>().FirstOrDefault(f => f.Value<string>("sel") == Primary);

                if (F != null && F.Value<bool>("inView") && !F.Value<bool>("covered"))
                {
                    if (Last != null) TraceLogin($"поле {Primary} свободно");
                    return F;
                }

                string Reason = F == null ? "страница не читается" :
                    !F.Value<bool>("present") ? "поля нет в DOM" :
                    !F.Value<bool>("inView") ? "вне области видимости, box=" + F["box"].ToString(Formatting.None) :
                    "перекрыто «" + F.Value<string>("by") + "»";

                if (Reason != Last)
                {
                    Last = Reason;

                    Program.Logger.Warn($"[AccountBrowser] полем {Primary} нельзя пока пользоваться: {Reason}. " +
                        $"Страница: {DescribeScreenState(S)}");
                    TraceLogin($"{Primary}: {Reason}");
                }

                if (Waited >= BudgetMs) return null;

                // За экраном без оверлея — подводим сами; при залоченной прокрутке это не сработает.
                if (!Scrolled && F != null && F.Value<bool>("present") && !F.Value<bool>("inView") &&
                    (S["blockers"] == null || !S["blockers"].HasValues) && !S.Value<bool>("locked"))
                {
                    Scrolled = true;
                    try { await page.EvaluateExpressionAsync("(() => { const e = document.querySelector('" + Primary + "'); if (e) e.scrollIntoView({block: 'center'}); })()"); }
                    catch { }
                }

                await Task.Delay(PollMs);
                Waited += PollMs;
            }
        }

        /// <summary>
        /// Своя задача Роблокса по srcdoc-кадру: по URL кадр не находится, читаем его содержимое.
        /// null — кадра нет.
        /// </summary>
        private async Task<string> ChallengeFrameAsync(Page page)
        {
            try
            {
                foreach (Frame F in page.Frames)
                {
                    string U = F.Url ?? "";

                    // Кадр с задачей либо srcdoc (URL неинформативен), либо на адресе challenge-сервиса.
                    if (!(U == "about:srcdoc" || U.Contains("challenge") || U.Contains("captcha") || U.Contains("/pow/"))) continue;

                    try
                    {
                        string Text = await F.EvaluateFunctionAsync<string>(@"() => (document.body ? document.body.innerText : '').replace(/\s+/g, ' ').trim().slice(0, 120)");
                        if (string.IsNullOrWhiteSpace(Text)) continue;

                        return $"собственная задача Роблокса в кадре «{(U == "about:srcdoc" ? "srcdoc" : U.Split('?')[0])}», текст: {Text}";
                    }
                    catch { }
                }
            }
            catch { }

            return null;
        }


        private static readonly HashSet<string> ProfilesInUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly object ProfilesGate = new object();

        public AccountBrowser() { }

        public AccountBrowser(Account account, string Url = null, string Script = null, Func<Page, Task> PostNavigation = null)
        {
            _ = LaunchBrowser(Url ?? string.Empty, Script: Script, PostNavigation: PostNavigation, PostPageCreation: () => page.SetCookieAsync(new CookieParam
            {
                Name = ".ROBLOSECURITY",
                Domain = ".roblox.com",
                Expires = (DateTime.Now.AddYears(1) - DateTime.MinValue).TotalSeconds,
                HttpOnly = true,
                Secure = true,
                Url = "https://roblox.com",
                Value = account.SecurityToken
            }));
        }

        public async Task LaunchBrowser(string Url = "https://roblox.com/", Func<Task> PostPageCreation = null, Func<Page, Task> PostNavigation = null, string Script = null, string[] Arguments = null)
        {
            if (string.IsNullOrEmpty(Url)) Url = "https://roblox.com/";

            if (Position != null && Index >= 0 && ScreenGrid != null && ScreenGrid.Count > 0)
                Position = ScreenGrid[Index % (ScreenGrid.Count - 1)];
            else
                Position = new Vector2(Screen.PrimaryScreen.WorkingArea.Width / 2 - (Size.X / 2), Screen.PrimaryScreen.WorkingArea.Height / 2 - (Size.Y / 2));

            List<string> Args = new List<string>(Arguments ?? Array.Empty<string>());

            // Без флага при убитом вместе с приложением Chrome (exit_type=Crashed в профиле)
            // при следующем запуске поверх окна висит уведомление «Chrome неправильно закрылся».
            Args.Add("--hide-crash-restore-bubble");

            // The real browser build reports navigator.webdriver through the blink AutomationControlled
            // feature; hiding it keeps CDP-driven launches from advertising themselves as automated.
            if (!Args.Contains("--disable-blink-features=AutomationControlled"))
                Args.Add("--disable-blink-features=AutomationControlled");

            string ExtensionPath = Path.Combine(Environment.CurrentDirectory, "extension");
            string ConfigPath = Path.Combine(Environment.CurrentDirectory, "BrowserConfig.json");
            BrowserConfig Config = null;

            if (Directory.Exists(ExtensionPath))
                Args.AddRange(new string[] { $@"--disable-extensions-except=""{ExtensionPath}""", $@"--load-extension=""{ExtensionPath}""" });
            if (File.Exists(ConfigPath))
                File.ReadAllText(ConfigPath).TryParseJson(out Config);

            if (Config?.CustomArguments != null) Args.AddRange(Config.CustomArguments);

            if (Arguments == null)
                Args.AddRange(new string[] { $"--window-size=\"{(int)Size.X},{(int)Size.Y}\"", $"--window-position=\"{(int)Position.X},{(int)Position.Y}\"" });

            string ProxiesPath = Path.Combine(Environment.CurrentDirectory, "proxies.txt");
            string ProxyString = string.Empty, Username = string.Empty, Password = string.Empty;

            if (AccountManager.General.Get<bool>("UseProxies") && File.Exists(ProxiesPath))
            { // Format: [optional protocol://]ip:port@user:pass / socks5://1.2.3.4:999@user:pass
                Random Rng = new Random();
                string ChosenProxy = null;

                int Timeout = AccountManager.General.Exists("ProxyTimeout") ? AccountManager.General.Get<int>("ProxyTimeout") : 3000;
                int Limit = AccountManager.General.Exists("ProxyTestLimit") ? AccountManager.General.Get<int>("ProxyTestLimit") : 10;
                // Пул тасуется: без этого всегда бралась первая строка proxies.txt, и Роблокс
                // по кругу видел одну и ту же пару IP+профиль.
                List<string> Proxies = File.ReadAllLines(ProxiesPath)
                    .Select(x => x.Trim())
                    .Where(x => !string.IsNullOrEmpty(x) && !x.StartsWith("#"))
                    .OrderBy(x => Rng.Next())
                    .ToList();

                for (int i = 0; i < Limit; i++)
                {
                    if (i > Proxies.Count - 1) break;

                    ProxyString = Proxies[i];
                    ChosenProxy = ProxyString;

                    string _Proxy = ProxyString;

                    if (_Proxy.Contains("://"))
                        _Proxy = _Proxy.Substring(_Proxy.IndexOf("://") + 3);

                    Uri ProxyUrl = new Uri($"http://{(_Proxy.Contains("@") ? _Proxy.Substring(0, _Proxy.IndexOf('@')) : _Proxy)}");

                    if (ProxyString.Contains("@") && ProxyString.Substring(ProxyString.IndexOf('@')).Contains(':'))
                    {
                        string Combo = ProxyString.Substring(ProxyString.IndexOf('@') + 1);

                        ProxyString = ProxyString.Substring(0, ProxyString.IndexOf('@'));
                        Username = Combo.Substring(0, Combo.IndexOf(':'));
                        Password = Combo.Substring(Combo.IndexOf(':') + 1);
                    }

                    ProxyType Protocol = ProxyType.Http;

                    if (ProxyString.StartsWith("socks5://"))
                        Protocol = ProxyType.Socks5;
                    else if (ProxyString.StartsWith("socks4://"))
                        Protocol = ProxyType.Socks4;

                    Proxy = new ProxyClient(ProxyUrl.Host, ProxyUrl.Port, Username, Password, Protocol);

                    using (var Handler = new HttpClientHandler() { Proxy = Proxy })
                    using (var Client = new HttpClient(Handler) { Timeout = TimeSpan.FromMilliseconds(Timeout) })
                        try { (await Client.GetAsync("https://auth.roblox.com/")).EnsureSuccessStatusCode(); } catch { ProxyString = string.Empty; }

                    if (!string.IsNullOrEmpty(ProxyString)) break;
                }

                if (!string.IsNullOrEmpty(ProxyString))
                {
                    ProxyString = Proxy?.GetProxy(null).Authority ?? ProxyString;

                    if (ProxyString.StartsWith("http://") || ProxyString.StartsWith("https://"))
                        ProxyString = ProxyString.Substring(ProxyString.IndexOf("://") + 3);

                    Args.Add($"--proxy-server={ProxyString}");
                    ActiveProxyHost = ProxyHostOf(ChosenProxy);
                    Program.Logger.Info($"[AccountBrowser] браузер идёт через прокси {ActiveProxyHost}; " +
                        $"в пуле {Proxies.Count} строк, порядок на этот запуск случайный");
                }
                else
                    Program.Logger.Warn($"[AccountBrowser] ни один прокси из пула ({Proxies.Count} строк) не ответил - " +
                        "браузер пойдёт напрямую, с IP машины");
            }

            var Options = new LaunchOptions
            {
                Headless = false,
                DefaultViewport = null,
                Args = Args.ToArray(),
                // --ignore-certificate-errors только выдаёт браузер; у roblox.com сертификат настоящий.
                AcceptInsecureCerts = false,
                // Persistent, per-slot profile (8 rotating slots): PerimeterX/Cloudflare trust cookies and
                // localStorage survive restarts, so the (IP, profile) pair builds reputation and gets
                // challenged less often. Stale Roblox sessions are cleared in LoginTask before the
                // login page loads.
                // Набор аргументов по умолчанию: IgnoreDefaultArgs=true в PuppeteerSharp 20.2.6
                // его не убирает, режет только IgnoredDefaultArgs (точно по строке). Здесь лежит
                // то, от чего толку нет или вред есть; остальное оставлено намеренно:
                // --disable-background-timer-throttling и --disable-backgrounding-occluded-windows
                // держат proof-of-work окна входа в активном состоянии, когда окно свёрнуто,
                // --disable-sync и --disable-extensions гасят служебные пузыри профиля.
                IgnoreDefaultArgs = true,
                IgnoredDefaultArgs = new[]
                {
                    // Главный признак автоматизации: плашка «под управлением автоматизированного
                    // тестового ПО», navigator.webdriver=true и 403 от сервисов Роблокса в той же сессии.
                    "--enable-automation",
                    // Плашка «неподдерживаемый флаг командной строки» на окне; тоже признак автоматизации.
                    "--enable-blink-features=IdleDetection",
                    // Подменяет цветовой профиль монитора на sRGB — видно в скриншотах окна и в canvas-отпечатке.
                    "--force-color-profile=srgb",
                    // Мёртв с Chrome 63; выглядит как признак автоматизации.
                    "--disable-infobars",
                    // Пустое значение.
                    "--enable-features=",
                    // macOS/Linux; на Windows пустое место.
                    "--use-mock-keychain",
                    "--password-store=basic",
                    // Тоже Linux.
                    "--disable-dev-shm-usage",
                    // Их набор полностью заменяется своим ниже: при повторяющемся флаге Chrome
                    // берёт первое вхождение, поэтому переопределить можно только убрав их.
                    "--disable-features=Translate,AcceptCHFrame,MediaRouter,OptimizationHints,ProcessPerSiteUpToMainFrameThreshold",
                },
            };

            // Свой набор: добавлен TranslateUI — иначе поверх окна входа всплывает «Перевести
            // эту страницу?» (страница английская, интерфейс русский); одного Translate мало.
            if (!Args.Any(a => a.StartsWith("--disable-features=")))
                Args.Add("--disable-features=Translate,TranslateUI,AcceptCHFrame,MediaRouter," +
                         "OptimizationHints,ProcessPerSiteUpToMainFrameThreshold");

            // Отпечаток оставляем настоящий, без стелса: StealthPlugin перезаписывает languages,
            // hardwareConcurrency и WebGL-рендерер старыми приближениями 2021 года и добавляет
            // chrome.runtime/csi/loadTimes, которых в обычном браузере нет. Эти расхождения
            // между полями отпечатка Роблоксу достаточно для челленджей, поэтому по умолчанию выключен.
            bool Stealth = AccountManager.General.Exists("StealthPlugin") && AccountManager.General.Get<bool>("StealthPlugin");

            // Движок: сначала установленный в системе Chrome (его UA и UA-CH уже согласованы),
            // при неудаче — Chrome for Testing из PuppeteerSharp. CfT отстаёт от системной
            // версии и расхождение UA с UA-CH антибот Роблокса замечает.
            // Запасной вариант нужен: PuppeteerSharp 20.2.6 не гарантирует согласие по CDP
            // с новыми версиями Chrome.
            List<string> Engines = new List<string>();
            string InstalledChrome = ResolveInstalledChrome();

            if (InstalledChrome != null) Engines.Add(InstalledChrome);
            Engines.Add(null);

            browser = null;
            ActiveProfile = null;
            bool UsingInstalledChrome = false;
            string EngineFullVersion = PuppeteerSharp.BrowserData.Chrome.DefaultBuildId;
            Exception LaunchError = null;

            foreach (string Exe in Engines)
            {
                Options.ExecutablePath = Exe;

                if (Exe == null)
                {
                    // First run downloads Chrome for Testing into %LOCALAPPDATA%\PuppeteerSharp — this is
                    // the one place where the login button can sit doing nothing for minutes, so the
                    // download gets a record of its own before it starts.
                    Program.Logger.Info($"[AccountBrowser] скачиваю Chrome for Testing {PuppeteerSharp.BrowserData.Chrome.DefaultBuildId} " +
                        $"в {Fetcher.CacheDir} — в первый раз это может занять минуты, дальше этот шаг пропускаем");

                    DateTime DownloadStart = DateTime.UtcNow;
                    await Fetcher.DownloadAsync(PuppeteerSharp.BrowserData.Chrome.DefaultBuildId);

                    EngineFullVersion = PuppeteerSharp.BrowserData.Chrome.DefaultBuildId;
                    Program.Logger.Warn($"[AccountBrowser] стартую Chrome for Testing {EngineFullVersion} (запасной движок), " +
                        $"скачивание заняло {Math.Round((DateTime.UtcNow - DownloadStart).TotalSeconds)} с");
                }
                else
                {
                    EngineFullVersion = ProductVersionOf(Exe) ?? "0.0.0.0";
                    Program.Logger.Info($"[AccountBrowser] стартую установленный Chrome {EngineFullVersion} ({Exe})");
                }

                // Слот профиля: родной слот аккаунта первый в очереди, за ним свободные; при
                // неудаче пробуем следующий. Раньше для нового аккаунта (Index = -1) всегда
                // брался chrome-profile-0, и занятый профиль ронял запуск ("Failed to launch browser!").
                //
                // Профили разделены по движку: Chrome не открывает профиль, который последний раз
                // трогал более новый Chrome. Если системный Chrome на профиле сорвался, запасному
                // CfT он уже не подойдёт — для CfT свои слоты (chrome-profile-N-cft).
                foreach (string Profile in ProfileCandidates(Index, Exe != null))
                {
                    Options.UserDataDir = Profile;

                    Browser B = null;

                    try
                    {
                        B = Stealth
                            ? (Browser)await new PuppeteerExtra().Use(new StealthPlugin()).LaunchAsync(Options)
                            : (Browser)await Puppeteer.LaunchAsync(Options);

                        // Заодно проверка, что CDP отвечает: иначе о молчащем движке узнали бы
                        // только по таймаутам.
                        Page P = (Page)(await B.PagesAsync())[0];

                        browser = B;
                        page = P;
                        ActiveProfile = Profile;
                        UsingInstalledChrome = Exe != null;
                        LaunchError = null;
                        break;
                    }
                    catch (Exception x)
                    {
                        // После неудачной попытки Chrome надо закрыть, иначе он висит окном на столе.
                        if (B != null)
                        {
                            try
                            {
                                Task Closing = B.CloseAsync();
                                if (await Task.WhenAny(Closing, Task.Delay(3000)) != Closing) B.Dispose();
                            }
                            catch { try { B.Dispose(); } catch { } }
                        }

                        LaunchError = x;
                        Program.Logger.Warn($"[AccountBrowser] не удалось поднять {(Exe != null ? "установленный Chrome" : "Chrome for Testing")} " +
                            $"на профиле «{Path.GetFileName(Profile)}» ({x.Message.Split('\n')[0].Trim()}) - пробую дальше");
                    }
                }

                if (browser != null) break;
            }

            if (browser == null) throw LaunchError;

            if (!string.IsNullOrEmpty(ActiveProfile))
                lock (ProfilesGate) ProfilesInUse.Add(ActiveProfile);

            if (!string.IsNullOrEmpty(ActiveProfile))
                browser.Disconnected += (s, e) =>
                {
                    lock (ProfilesGate) ProfilesInUse.Remove(ActiveProfile);
                    Proxy?.Dispose();

                    if (!AccountAdded && LoginStartUtc != DateTime.MinValue)
                        TraceLogin("соединение с браузером закрыто, аккаунт так и не добавлен");
                };
            else if (Proxy != null) browser.Disconnected += (s, e) => Proxy.Dispose();

            // Process.Exited даёт код возврата: видно, убили процесс извне или Chrome завершился сам.
            try
            {
                Process Proc = browser.Process;

                if (Proc != null)
                {
                    Proc.EnableRaisingEvents = true;

                    Proc.Exited += (s, e) =>
                    {
                        // ExitCode может быть уже недоступен, если PuppeteerSharp освободил процесс.
                        string Code;
                        try { Code = Proc.ExitCode.ToString(); } catch { Code = "недоступен (PuppeteerSharp уже снял процесс)"; }

                        Program.Logger.Warn($"[AccountBrowser] процесс браузера завершился с кодом {Code} " +
                            $"({(AccountAdded ? "аккаунт добавлен — закрыли сами" : "аккаунт не добавлен")}); " +
                            $"профиль «{(ActiveProfile != null ? Path.GetFileName(ActiveProfile) : "неизвестен")}»");
                        TraceLogin("процесс браузера завершился, код " + Code);
                    };
                }
            }
            catch (Exception x)
            {
                Program.Logger.Warn("[AccountBrowser] не удалось подписаться на завершение процесса браузера: " + x.Message.Split('\n')[0]);
            }

            // UA-подсказки (sec-ua / navigator.userAgentData) правим только для Chrome for Testing:
            // у установленного Chrome UA и UA-CH уже согласованы, подмена добавила бы расхождение.
            // CDP требует в каждом элементе fullVersionList и brand, и version, и fullVersion;
            // раньше передавали только fullVersion, и вызов падал с "Failed to deserialize
            // params.userAgentMetadata.fullVersionList.version - BINDINGS: mandatory field missing".
            if (!UsingInstalledChrome)
            {
                string ChromeVersion = EngineFullVersion.Split('.')[0];
                string UA = $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{EngineFullVersion} Safari/537.36";

                await page.SetUserAgentAsync(UA);

                try
                {
                    await page.Client.SendAsync("Emulation.setUserAgentOverride", new
                    {
                        userAgent = UA,
                        platform = "Windows",
                        userAgentMetadata = new
                        {
                            brands = new[]
                            {
                                new { brand = "Chromium", version = ChromeVersion },
                                new { brand = "Google Chrome", version = ChromeVersion },
                                new { brand = "Not?A_Brand", version = "24" }
                            },
                            fullVersionList = new[]
                            {
                                new { brand = "Chromium", version = ChromeVersion, fullVersion = EngineFullVersion },
                                new { brand = "Google Chrome", version = ChromeVersion, fullVersion = EngineFullVersion },
                                new { brand = "Not?A_Brand", version = "24", fullVersion = "24.0.0.0" }
                            },
                            platform = "Windows",
                            platformVersion = "15.0.0",
                            mobile = false,
                            architecture = "x86",
                            model = "",
                            bitness = "64",
                            wow64 = false
                        }
                    });
                }
                catch (Exception ex) { Program.Logger.Error($"[AccountBrowser] Failed to override userAgentMetadata: {ex.Message}"); }
            }

            if (Config?.PreNavigateActions != null)
                foreach (var action in Config.PreNavigateActions)
                {
                    if (!Uri.IsWellFormedUriString(action.Key, UriKind.Absolute)) continue;

                    await page.GoToAsync(action.Key);
                    await page.EvaluateExpressionAsync(action.Value);
                }

            if (Config?.PreNavigateScripts != null)
                foreach (var script in Config.PreNavigateScripts)
                    await page.EvaluateExpressionAsync(script);

            if (PostPageCreation != null) try { await PostPageCreation(); } catch { }

            try { await page.GoToAsync(Url, new NavigationOptions { Referer = "https://google.com/", Timeout = 300000 }); } catch { }

            if (!string.IsNullOrEmpty(Script)) await page.EvaluateExpressionAsync(Script);

            page.FrameAttached += Page_FrameAttached;

            if (PostNavigation != null) try { await PostNavigation(page); } catch { }

            if (Config?.PostNavigateScripts != null)
                foreach (var script in Config.PostNavigateScripts)
                    await page.EvaluateExpressionAsync(script);
        }

        public async Task Login(string Username = "", string Password = "", string[] Arguments = null)
        {
            // Единственный путь входа — встроенный браузер WebView2 (Edge-рантайм) без CDP.
            // Ветки Chrome+CDP и чистого HTTP из входа убраны: капча и инфобар «управляет
            // автоматическим тестовым ПО» приходили именно от них.
            BeginLoginTrace(Username);

            TraceLogin("движок: встроенный браузер WebView2, без отладочного протокола");

            // Отдельный user-data каталог для WebView2: профиль Chrome (chrome-profile-N) он не понимает.
            string Wv2Profile = Path.Combine(Environment.CurrentDirectory,
                "wv2-profile-" + (Index < 0 ? 0 : Index % 8));

            WebView2LoginResult R = await WebView2Login.RunAsync(
                Username, Password, Wv2Profile, TraceLogin);
            if (R.Success)
            {
                TraceLogin("кука сессии получена (длина " + (R.Cookie?.Length ?? 0) + "), добавляю аккаунт в RAM");
                try
                {
                    Account Added = AccountManager.AddAccount(R.Cookie, Password);

                    // Проверка не прошла — куку не выбрасываем: лок /not-approved обычно
                    // снимается за десятки секунд. Ждём 15 с и повторяем.
                    for (int Try = 1; Try <= 2 && Added == null; Try++)
                    {
                        TraceLogin("Роблокс пока не принял куку сессию по данным аккаунта (вероятно, лок /not-approved) — повтор через 15 с");
                        await Task.Delay(15000);
                        Added = AccountManager.AddAccount(R.Cookie, Password);
                    }

                    if (Added == null)
                    {
                        // Лок не снялся — добавляем без проверки именем из диалога: кука и
                        // пароль сохраняются, данные подтянутся при следующем удачном добавлении.
                        TraceLogin("Роблокс всё ещё не отдаёт данные аккаунта по куке — добавляю без проверки (кука и пароль сохранятся, данные подтянутся при следующем добавлении)");
                        Added = AccountManager.AddAccount(R.Cookie, Password, null, Username);
                    }

                    if (Added != null)
                    {
                        TraceLogin("аккаунт добавлен в список: " + Added.Username + " (ID " + Added.UserID + ")");
                        Program.Logger.Info($"[вход] WebView2: аккаунт {Added.Username} добавлен в RAM, cookie {R.Cookie.Length} Б" + (Added.UserID < 0 ? " (без проверки — аккаунт локен)" : ""));
                    }
                    else
                    {
                        TraceLogin("Роблокс не принял куку сессию — аккаунт не добавлен (Account.Valid=false)");
                        Program.Logger.Warn("[вход] WebView2: кука получена, но аккаунт не добавился — Роблокс не вернул данные по куке");
                        NotifyUser(Username, "Аккаунт не добавился",
                            "Кука сессии получена, но Роблокс не вернул по ней данные аккаунта. " +
                            "Повтори добавление — иногда помогает второй заход.");
                    }
                }
                catch (Exception Ex)
                {
                    TraceLogin("сбой добавления в RAM: " + Ex.Message);
                    Program.Logger.Error("[вход] WebView2: сбой AddAccount: " + Ex);
                }
                return;
            }

            TraceLogin("встроенный браузер не довёл: " + R.FailReason);
            Program.Logger.Info("[вход] WebView2 не довёл: " + R.FailReason);
        }

        /// <summary>
        /// Вход без браузера (HTTP + proof-of-work). В текущей версии не вызывается: вход идёт
        /// через WebView2; метод оставлен на случай возврата к HTTP-ветке.
        /// true — аккаунт добавлен или Роблокс отверг сами данные; false — нужен браузер.
        /// </summary>
        private async Task<bool> LoginOverHttp(string Username, string Password)
        {
            RobloxHttpLogin.Result R = await RobloxHttpLogin.LoginAsync(Username, Password,
                RobloxHttpLogin.PickProxyLine(),
                Message =>
                {
                    LoginTrace.Line("вход " + Username, Message);
                    Program.Logger.Info($"[вход {Username}] {Message}");
                });

            if (R.Ok && !string.IsNullOrEmpty(R.SessionCookie))
            {
                var Added = AccountManager.AddAccount(R.SessionCookie, Password);

                if (Added != null)
                {
                    Program.Logger.Info($"[вход] {Username}: готово чистым HTTP за {R.Ms} мс " +
                        $"(прокси {(string.IsNullOrEmpty(R.ProxyHost) ? "нет" : R.ProxyHost)}), аккаунт в списке");
                    return true;
                }

                NotifyUser(Username, "Аккаунт не добавился",
                    "Роблокс выдал куку сессии, но по ней не вернул данные аккаунта. " +
                    "Пробую довести вход окном браузера.");

                Program.Logger.Warn($"[вход] {Username}: куку получил, но Роблокс по ней аккаунт не " +
                    "вернул (my/account/json) — пробую браузером");
                return false;
            }

            if (R.TwoStepRequired)
            {
                Program.Logger.Warn($"[вход] {Username}: аккаунт просит двухшаговую проверку — " +
                    "её проходит только человек, открываю браузер");
                return false;
            }

            // Неверный пароль/заблокированный аккаунт: окном это не чинится, второй раз тот же
            // запрос даст тот же ответ. Пишем в лог ровно то, что сказал Роблокс.
            if (R.Status == 400 || R.Status == 401 ||
                (R.Status == 403 && string.IsNullOrEmpty(R.ChallengeType) && R.ErrorCode >= 0))
            {
                string Said = string.IsNullOrEmpty(R.ErrorMessage) ? "сообщения Роблокса не было" : "«" + R.ErrorMessage + "»";

                Program.Logger.Error($"[вход] {Username}: Роблокс отказал в самих данных - HTTP " +
                    $"{R.Status}{(R.ErrorCode >= 0 ? " code=" + R.ErrorCode : "")} " +
                    $"{(string.IsNullOrEmpty(R.ErrorMessage) ? "без сообщения" : Said)}; " +
                    "браузер тут не поможет");

                NotifyUser(Username, "Роблокс не принял эти данные",
                    $"Сказал HTTP {R.Status}" + (R.ErrorCode >= 0 ? $" (код {R.ErrorCode})" : "") + $": {Said}\n\n" +
                    "Окно браузера тут ничего не меняет: тот же запрос даст тот же ответ. " +
                    "Проверьте логин и пароль.");

                return true;
            }

            Program.Logger.Warn($"[вход] {Username}: чистым HTTP не вышло ({R}) — пробую браузером");
            return false;
        }

        /// <summary>
        /// Показать человеку причину неудачного входа (только интерактивный путь): иначе отказ
        /// виден лишь в журнале.
        /// </summary>
        private void NotifyUser(string Username, string Title, string Message)
        {
            if (!Interactive) return;

            try
            {
                Program.Logger.Info($"[вход {Username}] показываю человеку: {Title} — {Message.Replace("\n", " ")}");
                MessageBox.Show(Message, Title + " — " + Username, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception x) { Program.Logger.Warn($"[вход {Username}] окно показать не вышло: {x.Message}"); }
        }

        public async Task LoginTask(Page page, string Username = "", string Password = "")
        {
            page.RequestFinished += Page_RequestFinished;
            page.Request += Page_Request;

            BeginLoginTrace(Username);
            TraceLogin($"окно открыто на {page.Url}; профиль " +
                $"«{(ActiveProfile != null ? Path.GetFileName(ActiveProfile) : "неизвестен")}»" +
                $"{(string.IsNullOrEmpty(ActiveProxyHost) ? ", прокси нет" : ", прокси " + ActiveProxyHost)}");

            // The persistent profile may still hold a valid Roblox session from a previous run,
            // which would make /login redirect to /home and the login form never appear. Wipe the
            // auth cookies only - PerimeterX/Cloudflare trust cookies are kept on purpose.
            try
            {
                List<CookieParam> AuthCookies = (await page.GetCookiesAsync("https://roblox.com/")).Where(c => c.Name == ".ROBLOSECURITY" || c.Name.StartsWith("RBXSession")).ToList();
                if (AuthCookies.Count > 0)
                {
                    await page.DeleteCookieAsync(AuthCookies.Select(c => new CookieParam { Name = c.Name, Domain = c.Domain, Path = c.Path }).ToArray());
                    await page.GoToAsync("https://roblox.com/login", new NavigationOptions { Timeout = 60000 });
                    Program.Logger.Info("Cleared leftover session cookies from the persistent browser profile.");
                    TraceLogin($"убрал старых сессионных кук: {AuthCookies.Count}, страница открыта заново");
                }
            }
            catch (Exception ex) { Program.Logger.Warn($"[AccountBrowser] Could not clear stale session cookies: {ex.Message}"); }

            // Снимок сессионных кук до входа: признаком удачного входа служит появившаяся
            // .ROBLOSECURITY, а не конкретный POST /v2/login — одноразовый код, passkey и QR
            // уходят на другие адреса, и по POST такой вход не ловился.
            await SnapshotSessionCookiesAsync(page);

            // За окном следит WatchLoginCompletionAsync — до новой куки, закрытия окна или таймаута.
            // LoginTask её не ждёт: кнопка «Добавить» должна остаться отзывчивой.
            _ = Task.Run(() => WatchLoginCompletionAsync(page));

            // If an anti-bot challenge is already on screen (very risky IP), the modal blocks the
            // form - wait for it to be solved before filling anything.
            await WaitForChallengeAsync(page, 120000);

            await page.EvaluateExpressionAsync(@"document.body.classList.remove(""light-theme"");document.body.classList.add(""dark-theme"");");

            JObject Form = await ScreenStateAsync(page, UsernameField, PasswordField);

            if (Form != null)
            {
                // Вариант страницы пишется в журнал всегда: у Роблокса два макета (новый «Sign in»
                // и старый «Login to Roblox» с Quick Sign-in), по записи видно, какой поймал профиль.
                Program.Logger.Info($"[AccountBrowser] Страница входа: {DescribeScreenState(Form)}");
                TraceLogin("страница: " + DescribeScreenState(Form));
            }

            if (string.IsNullOrEmpty(Username) || string.IsNullOrEmpty(Password))
            {
                // Данные не переданы: форма остаётся открыта для ручного ввода, аккаунт добавит
                // WatchLoginCompletionAsync по новой сессионной куке.
                Program.Logger.Info("[AccountBrowser] Логин и пароль не переданы — форма открыта для ручного ввода, " +
                    "за окончанием входа слежу отдельно");
                return;
            }

            try
            {
                bool FilledUser = (await FillFieldAsync(page, UsernameField, Username)) == Username;
                bool FilledPass = (await FillFieldAsync(page, PasswordField, Password)) == Password;

                if (!FilledUser || !FilledPass)
                {
                    Program.Logger.Error($"Login fields could not be filled reliably (user: {FilledUser}, pass: {FilledPass}) - login not submitted");
                    TraceLogin($"поля не заполнены (user: {FilledUser}, pass: {FilledPass}) — вход не отправлен");
                    return;
                }

                await Task.Delay(300);

                // Final pre-submit check: React re-renders are not on a fixed schedule, so even
                // a field that was stable a moment ago can get wiped right before the click.
                // Re-verify both fields and re-fill anything that got wiped (by now React is
                // fully hydrated, so the refill will stick).
                if (await ReadFieldAsync(page, UsernameField) != Username)
                    await FillFieldAsync(page, UsernameField, Username);
                if (await ReadFieldAsync(page, PasswordField) != Password)
                    await FillFieldAsync(page, PasswordField, Password);
                await Task.Delay(300);

                if (await ReadFieldAsync(page, UsernameField) == Username && await ReadFieldAsync(page, PasswordField) == Password)
                {
                    await SubmitLoginAsync(page);

                    // Anti-bot (PerimeterX/HUMAN) can challenge the login: a captcha modal shows up
                    // and the login POST is rejected until the challenge is passed - the frontend's
                    // "An unknown error occurred. Please try again." is exactly this case. Wait for
                    // the challenge to be solved (manually in the window, or by the Nopecha extension
                    // if one is installed in the 'extension' folder), retrying the submit in between.
                    await WaitForLoginCompletionAsync(page, Username, Password);
                }
                else
                    Program.Logger.Error($"Login fields could not be kept filled before submit (user=\"{await ReadFieldAsync(page, UsernameField)}\", pass={(await ReadFieldAsync(page, PasswordField))?.Length ?? 0} chars) - login NOT submitted");
            }
            catch (Exception ex)
            {
                Program.Logger.Error($"An exception was caught while trying to automatically log in: {ex}");
                TraceLogin("исключение: " + ex.GetType().Name + ": " + Short(ex.Message));
            }
        }

        private static string Short(string Text)
        {
            Text = (Text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return Text.Length <= 200 ? Text : Text.Substring(0, 200) + "…";
        }

        /// <summary>
        /// Тело запроса входа содержит пароль открытым текстом; в журнал он маскируется
        /// так же, как заголовки с куками в Account.Headers.
        /// </summary>
        private static string MaskPassword(string Json)
        {
            if (string.IsNullOrEmpty(Json)) return "<пусто>";

            try
            {
                return Regex.Replace(Json, "(\"password\"\\s*:\\s*)\"[^\"]*\"", "$1\"***\"");
            }
            catch { return "<тело запроса спрятано>"; }
        }

        private async Task SnapshotSessionCookiesAsync(Page page)
        {
            try
            {
                PreLoginSessionCookies.Clear();

                foreach (CookieParam C in await page.GetCookiesAsync("https://roblox.com/"))
                    if (C.Name == ".ROBLOSECURITY") PreLoginSessionCookies.Add(C.Value);
            }
            catch { }
        }

        /// <summary>
        /// Сессионная кука, которой не было до входа, — признак удачного входа независимо от способа
        /// (пароль, одноразовый код, passkey, QR).
        /// </summary>
        private async Task<CookieParam> NewSessionCookieAsync(Page page)
        {
            try
            {
                return (await page.GetCookiesAsync("https://roblox.com/"))
                    .FirstOrDefault(C => C.Name == ".ROBLOSECURITY" && !string.IsNullOrEmpty(C.Value) &&
                                         !PreLoginSessionCookies.Contains(C.Value));
            }
            catch { return null; }
        }

        /// <summary>
        /// Следит за окном входа до новой сессионной куки, закрытия окна или таймаута.
        /// </summary>
        private async Task WatchLoginCompletionAsync(Page page)
        {
            const int BudgetMs = 15 * 60 * 1000;

            int Waited = 0;

            try
            {
                while (!SessionSeen && Waited < BudgetMs && browser != null && browser.IsConnected && !page.IsClosed)
                {
                    await Task.Delay(2000);
                    Waited += 2000;

                    CookieParam Cookie = await NewSessionCookieAsync(page);

                    if (Cookie != null)
                    {
                        // Пароль для AccountData.json вытаскивается из тела запроса входа в
                        // Page_RequestFinished; кука появляется почти одновременно с ним, поэтому
                        // ждём пару секунд, иначе аккаунт добавлялся бы без пароля.
                        await Task.Delay(3000);

                        await FinishLoginAsync(Cookie, $"новая сессионная кука через {(Waited + 3) / 1000} с после открытия окна");
                        return;
                    }

                    if (Waited % 60000 == 0)
                    {
                        JObject S = await ScreenStateAsync(page, UsernameField, PasswordField);

                        Program.Logger.Info($"[AccountBrowser] Окно входа открыто {Waited / 60000} мин, аккаунта всё нет. " +
                            $"Страница: {DescribeScreenState(S)}");
                        TraceLogin($"жду дальше ({Waited / 1000} с)");
                    }
                }

                if (SessionSeen) return;

                string Why = browser == null || !browser.IsConnected || page.IsClosed
                    ? "окно входа закрыли"
                    : $"вышло {BudgetMs / 60000} мин ожидания";

                Program.Logger.Warn($"[AccountBrowser] Вход не состоялся: {Why}. Аккаунт не добавлен. " +
                    $"Профиль: «{(ActiveProfile != null ? Path.GetFileName(ActiveProfile) : "неизвестен")}»");
                TraceLogin($"вход не состоялся: {Why}");
            }
            catch (Exception ex)
            {
                Program.Logger.Warn($"[AccountBrowser] Наблюдение за окном входа оборвалось: {ex.GetType().Name}: {Short(ex.Message)}");
                TraceLogin("наблюдение оборвалось: " + ex.GetType().Name + ": " + Short(ex.Message));
            }
        }

        /// <summary>
        /// Добавляем аккаунт ровно один раз, независимо от того, какой источник первым сообщил
        /// об удачном входе: ответ запроса или новая кука.
        /// </summary>
        private async Task FinishLoginAsync(CookieParam Cookie, string Why)
        {
            if (SessionSeen) return;

            SessionSeen = true;

            Program.Logger.Info($"[AccountBrowser] Вход завершился: {Why}");
            TraceLogin("вход завершился: " + Why);

            if (Cookie != null) await AddAccount(Cookie, Why);
        }

        private static async Task<string> ReadFieldAsync(Page page, string selector)
        {
            try
            {
                IElementHandle el = await page.QuerySelectorAsync(selector);
                return el != null ? await el.EvaluateFunctionAsync<string>("e => e.value") : null;
            }
            catch { return null; }
        }

        // Заполнение поля логина. Нативный сеттер value + dispatched 'input' оставляет в DOM
        // событие с isTrusted=false — антибот Роблокса смотрит именно на это. Поэтому: настоящий
        // клик по полю, выделение содержимого тройным кликом + Delete и печать через CDP
        // Input.dispatchKeyEvent (доверенные события) с задержками между буквами.
        // Поле читается обратно только для проверки результата.
        private async Task<string> FillFieldAsync(Page page, string selector, string value)
        {
            Random Rng = new Random();

            for (int attempt = 0; attempt < 3; attempt++)
            {
                IElementHandle el;
                try { el = await page.WaitForSelectorAsync(selector, new WaitForSelectorOptions { Visible = true, Timeout = 20000 }); }
                catch { return null; }

                if (el == null)
                {
                    Program.Logger.Warn($"[AccountBrowser] поля {selector.Split(',')[0]} на странице нет даже через 20 с " +
                        $"(попытка {attempt + 1})");
                    TraceLogin($"поля {selector.Split(',')[0]} нет на странице (попытка {attempt + 1})");
                    TraceLogin("страница: " + DescribeScreenState(await ScreenStateAsync(page, selector, "#login-button")));
                    continue;
                }

                try { await page.WaitForFunctionAsync("() => document.readyState === 'complete'", new WaitForFunctionOptions { Timeout = 15000 }); }
                catch { }

                // Поле трогаем только когда по нему реально можно кликнуть: ClickAsync скроллит
                // элемент в область видимости, и при залоченной под оверлеем прокрутке висит до
                // 180 с. Поэтому сначала снимок страницы (FieldPointAsync), потом клик по центру поля.
                JObject Spot = await FieldPointAsync(page, selector, FieldWaitMs);

                if (Spot == null)
                {
                    Program.Logger.Warn($"[AccountBrowser] поле {selector} было недоступно {FieldWaitMs / 1000} с " +
                        $"(попытка {attempt + 1}) - повторяю");
                    TraceLogin($"поле {selector} недоступно {FieldWaitMs / 1000} с (попытка {attempt + 1})");
                    await Task.Delay(400);
                    continue;
                }

                try
                {
                    await ((IPage) page).Mouse.ClickAsync(Spot.Value<decimal>("cx"), Spot.Value<decimal>("cy"),
                        new PuppeteerSharp.Input.ClickOptions { Count = 3, Delay = Rng.Next(40, 110) });
                    await Task.Delay(Rng.Next(90, 220));

                    if (!await IsFocusedAsync(el)) { await el.FocusAsync(); await Task.Delay(120); }
                    if (!await IsFocusedAsync(el))
                    {
                        Program.Logger.Warn($"[AccountBrowser] поле {selector} не приняло фокус (попытка {attempt + 1}) - повторяю");
                        TraceLogin($"{selector.Split(',')[0]} не приняло фокус (попытка {attempt + 1})");
                        await Task.Delay(400);
                        continue;
                    }

                    // Тройной клик выделил содержимое — снимаем нажатием Delete
                    // (нативный сеттер value дал бы событию isTrusted=false).
                    await el.PressAsync("Delete");

                    foreach (char ch in value)
                    {
                        await el.TypeAsync(ch.ToString());
                        await Task.Delay(Rng.Next(45, 140));
                    }

                    await Task.Delay(Rng.Next(350, 650));

                    string Typed = await el.EvaluateFunctionAsync<string>("e => e.value");
                    if (Typed == value) return Typed;

                    Program.Logger.Warn($"[AccountBrowser] после печати в {selector} значение не то " +
                        $"(ожидалось {value.Length} символов, получено {(Typed?.Length ?? 0)}) - повторяю");
                }
                catch (Exception ex)
                {
                    Program.Logger.Warn($"[AccountBrowser] печать в {selector} сорвалась: {ex.Message} - повторяю");
                }

                await Task.Delay(400);
            }

            return await ReadFieldAsync(page, selector);
        }

        private static Task<bool> IsFocusedAsync(IElementHandle el)
        {
            try { return el.EvaluateFunctionAsync<bool>("e => document.activeElement === e"); }
            catch { return Task.FromResult(false); }
        }

        // Returns a description of the anti-bot challenge currently on screen, or null if there is none.
        // Поверхности: PerimeterX/HUMAN (FunCaptcha), reCaptcha, Cloudflare Turnstile и своя
        // proof-of-work задача Роблокса.
        private async Task<string> DetectLoginChallengeAsync(Page page)
        {
            try
            {
                foreach (Frame f in page.Frames)
                {
                    try
                    {
                        string u = f.Url;
                        if (u == null) continue;

                        string Surface = SurfaceOfUrl(u);
                        if (Surface != null) return Surface + " (" + u.Split('?')[0] + ")";
                    }
                    catch { }
                }
            }
            catch { }

            try
            {
                return await page.EvaluateFunctionAsync<string>(@"() => {
                    // Известные поверхности челленджа; если ничего не совпало — null.
                    const q = (s) => { try { return document.querySelector(s); } catch (e) { return null; } };

                    if (q(""#px-captcha, .px-captcha, iframe[src*='px-cdn'], iframe[src*='humanetatest'], iframe[src*='perimeterx'], iframe[src*='funcaptcha'], iframe[src*='arkoselabs'], iframe[src*='cs.services.fnspace'], #ark-desired-content, #ark_ifr, iframe[title*='FunCaptcha' i]"")) return 'px-widget';
                    if (q(""#recaptcha-anchor, iframe[src*='recaptcha'], .grecaptcha-badge, iframe[title*='recaptcha' i]"")) return 'recaptcha-widget';
                    if (q("".cf-turnstile, iframe[src*='challenges.cloudflare.com'], input[name*='cf-turnstile-response' i]"")) return 'turnstile-widget';

                    const t = document.body ? document.body.innerText : '';
                    if (/verify you are (a )?human|we detected unusual activity|prove (that )?you.?re not a robot|too many requests|are you a robot/i.test(t)) return 'verify-human-text';

                    return null;
                }");
            }
            catch { }

            // Своя задача Роблокса ищется по блокерам снимка страницы: по URL кадров она не
            // находится (у srcdoc-кадра URL «about:srcdoc»), по чужим виджетам — тем более,
            // а текст задачи лежит внутри кадра и в innerText основного документа не виден.
            JObject S = await ScreenStateAsync(page, UsernameField, PasswordField);

            if (S == null) return null;

            JArray B = S.Value<JArray>("blockers");

            if (B != null && B.HasValues)
            {
                JObject First = B.OfType<JObject>().First();

                return $"roblox-own-overlay: {First.Value<string>("sel")} {First["box"]?.ToString(Formatting.None)}, " +
                       $"кадр «{First.Value<string>("src")}», прокрутка_lock={S.Value<bool>("locked")}" +
                       (string.IsNullOrEmpty(NetworkChallengeSurface) ? "" : ", сеть: " + NetworkChallengeSurface);
            }

            string InFrame = await ChallengeFrameAsync(page);
            if (InFrame != null) return InFrame + (string.IsNullOrEmpty(NetworkChallengeSurface) ? "" : ", сеть: " + NetworkChallengeSurface);

            return null;
        }

        private async Task<bool> HasLoginErrorBannerAsync(Page page)
        {
            try
            {
                return await page.EvaluateFunctionAsync<bool>("() => { var t = document.body ? document.body.innerText : ''; return /unknown error occurred/i.test(t); }");
            }
            catch { return false; }
        }

        // Автоклик по чекбоксу челленджа: у PerimeterX/reCaptcha/Turnstile это квадрат слева
        // виджета, у своей модалки Роблокса — кнопка с подписью. Клики идут через CDP
        // Input.dispatchMouseEvent: событие доверенное и не зависит от API PuppeteerSharp.
        private async Task TryAutoSolveLoginChallengeAsync(Page page)
        {
            string[][] Widgets = new[]
            {
                new[] { "iframe[src*='px-cdn'], iframe[src*='humanetatest'], iframe[src*='perimeterx'], #px-captcha, iframe[src*='funcaptcha'], iframe[src*='arkoselabs'], #ark-desired-content" },
                new[] { "iframe[src*='recaptcha'], #recaptcha-anchor" },
                new[] { "iframe[src*='challenges.cloudflare.com'], .cf-turnstile" }
            };

            Random Rng = new Random();

            foreach (string[] W in Widgets)
            {
                IElementHandle El;
                try { El = await page.QuerySelectorAsync(W[0]); }
                catch { continue; }
                if (El == null) continue;

                BoundingBox BB;
                try { BB = await El.BoundingBoxAsync(); }
                catch { continue; }
                if (BB.Width < 40 || BB.Height < 20) continue;

                decimal X = BB.X + Math.Max(20m, BB.Width / 10m) + Rng.Next(-3, 4);
                decimal Y = BB.Y + BB.Height / 2m + Rng.Next(-2, 3);

                await DispatchLoginClickAsync(page, X, Y);
                return;
            }

            // Модалка Роблокса (proof-of-work / «подтвердите, что вы человек»): ищем видимую
            // кнопку с подходящей подписью и кликаем по центру.
            try
            {
                string Raw = await page.EvaluateFunctionAsync<string>(@"() => {
                    const norm = (x) => (x || '').toLowerCase().replace(/[^a-z0-9]+/g, '');
                    const want = ['verify', 'verifyhuman', 'continue', 'submit', 'confirm', 'checkagain', 'imt-human', 'imhuman'];
                    const pool = Array.from(document.querySelectorAll('button, [role=button], input[type=submit], a'));
                    const n = pool.find((m) => {
                        if (m.disabled) return false;
                        const r = m.getBoundingClientRect();
                        if (r.width < 30 || r.height < 14) return false;
                        const cs = getComputedStyle(m);
                        if (cs.visibility === 'hidden' || cs.display === 'none' || Number(cs.opacity) === 0) return false;
                        return want.includes(norm(m.innerText) + norm(m.value) + norm(m.getAttribute('aria-label')));
                    });
                    if (!n) return null;
                    const r = n.getBoundingClientRect();
                    return JSON.stringify({ x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) });
                }");

                // Ответ просим строкой: PuppeteerSharp 20 десериализует его через System.Text.Json
                // и наполнить из него Newtonsoft JObject нельзя (падает на первом же булеане);
                // строку парсим сами.
                JObject Spot = string.IsNullOrEmpty(Raw) || Raw == "null" ? null : JObject.Parse(Raw);

                if (Spot != null)
                {
                    Program.Logger.Info("[AccountBrowser] кликаю по кнопке задачи Роблокса в основном документе");
                    TraceLogin("клик по задаче Роблокса (основной документ)");
                    await DispatchLoginClickAsync(page, Spot.Value<decimal>("x"), Spot.Value<decimal>("y"));
                }
            }
            catch { }

            // Кадр с задачей Роблокса (srcdoc или challenge-сервис): кнопка внутри кадра, в основном
            // документе её не видно. Srcdoc-кадр того же источника — читаем через contentDocument и
            // прибавляем координаты кнопки к смещению кадра; чужой кадр не открыть — кликаем в его центр.
            try
            {
                string Raw = await page.EvaluateFunctionAsync<string>(@"() => {
                    const norm = (x) => (x || '').toLowerCase().replace(/[^a-z0-9]+/g, '');
                    const want = ['verify', 'verifyhuman', 'continue', 'submit', 'confirm', 'checkagain', 'imt-human', 'imhuman', 'begin', 'press', 'start'];
                    const frames = Array.from(document.querySelectorAll('iframe[srcdoc], iframe[src*=""apis.roblox.com/challenge""], iframe[src*=""challenge"" i]'));
                    for (const f of frames) {
                        const outer = f.getBoundingClientRect();
                        if (outer.width < 40 || outer.height < 24) continue;
                        let doc = null;
                        try { doc = f.contentDocument; } catch (e) {}
                        if (!doc) return JSON.stringify({ x: Math.round(outer.left + outer.width / 2), y: Math.round(outer.top + outer.height / 2), how: 'центр чужого кадра' });
                        const pool = Array.from(doc.querySelectorAll('button, [role=button], input[type=submit], input[type=button], a'));
                        const n = pool.find((m) => {
                            if (m.disabled) return false;
                            const r = m.getBoundingClientRect();
                            if (r.width < 30 || r.height < 14) return false;
                            const cs = (m.ownerDocument.defaultView || window).getComputedStyle(m);
                            if (cs.visibility === 'hidden' || cs.display === 'none' || Number(cs.opacity) === 0) return false;
                            return want.includes(norm(m.innerText) + norm(m.value) + norm(m.getAttribute('aria-label')));
                        });
                        if (!n) continue;
                        const r = n.getBoundingClientRect();
                        return JSON.stringify({ x: Math.round(outer.left + r.left + r.width / 2), y: Math.round(outer.top + r.top + r.height / 2), how: 'кнопка внутри кадра' });
                    }
                    return null;
                }");

                JObject Spot = string.IsNullOrEmpty(Raw) || Raw == "null" ? null : JObject.Parse(Raw);

                if (Spot != null)
                {
                    Program.Logger.Info($"[AccountBrowser] кликаю по задаче Роблокса: {Spot.Value<string>("how")}");
                    TraceLogin($"клик по задаче Роблокса: {Spot.Value<string>("how")}");
                    await DispatchLoginClickAsync(page, Spot.Value<decimal>("x"), Spot.Value<decimal>("y"));
                }
            }
            catch { }
        }

        private static async Task DispatchLoginClickAsync(Page page, decimal X, decimal Y)
        {
            try
            {
                ICDPSession Session = await page.CreateCDPSessionAsync();
                await Session.SendAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = X, y = Y });
                await Task.Delay(new Random().Next(60, 160));
                await Session.SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = X, y = Y, button = "left", clickCount = 1 });
                await Session.SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = X, y = Y, button = "left", clickCount = 1 });
            }
            catch { }
        }

        // Определение поверхности антибота по URL кадра или запроса.
        private static string SurfaceOfUrl(string Url)
        {
            if (Url == null) return null;

            if (Url.Contains("px-cdn.net") || Url.Contains("humanetatest") || Url.Contains("perimeterx") ||
                Url.Contains("funcaptcha") || Url.Contains("arkoselabs") || Url.Contains("services.fnspace"))
                return "perimeterx/funcaptcha";

            if (Url.Contains("recaptcha")) return "recaptcha";
            if (Url.Contains("challenges.cloudflare.com") || Url.Contains("turnstile")) return "turnstile";
            if (Url.Contains("pow-puzzle") || Url.Contains("/pow/") || Url.Contains("challenge.roblox.com")) return "roblox-challenge";

            // Своя proof-of-work задача Роблокса ходит на apis.roblox.com/challenge, а не на
            // challenge.roblox.com.
            if (Url.Contains("apis.roblox.com/challenge") || Url.Contains("/challenge/v1/")) return "roblox-challenge-service";

            return null;
        }

        // Ждёт, пока челлендж уйдёт с экрана (решат руками или снимут кликом). Виджет кликается
        // не чаще MaxWidgetClicks раз с паузой WidgetClickSpacingMs — дальше клики только множат задачи.
        private async Task WaitForChallengeAsync(Page page, int timeoutMs)
        {
            int Waited = 0;
            int Clicks = 0;
            bool Announced = false;
            string Surface = null;
            DateTime LastClick = DateTime.MinValue;

            while (true)
            {
                string Challenge = await DetectLoginChallengeAsync(page);
                if (Challenge == null) return;

                if (!Announced)
                {
                    Announced = true;
                    Program.Logger.Warn("[AccountBrowser] челлендж до отправки формы: «" + Challenge + "» - кликаю чекбокс; " +
                        "если не уйдёт — решите вручную в окне браузера. Жду до " + (timeoutMs / 1000) + " с.");
                    TraceLogin("челлендж на странице: «" + Short(Challenge) + "», жду до " + (timeoutMs / 1000) + " с");
                }

                if (Challenge != Surface)
                {
                    Surface = Challenge;
                    Clicks = 0;

                    if (!AutoSolveCaptcha)
                    {
                        Program.Logger.Info("[AccountBrowser] на странице челлендж «" + Short(Challenge) +
                            "» — ручной: автоклик выключен (ломает payload), решите в окне браузера");
                        TraceLogin("челлендж «" + Short(Challenge) + "»: не вмешиваюсь, жду ручного решения");
                    }
                }

                if (AutoSolveCaptcha && Clicks < MaxWidgetClicks &&
                    (DateTime.UtcNow - LastClick).TotalMilliseconds >= WidgetClickSpacingMs)
                {
                    Clicks++;
                    LastClick = DateTime.UtcNow;
                    Program.Logger.Info($"[AccountBrowser] клик по виджету челленджа, попытка {Clicks}/{MaxWidgetClicks}");
                    await TryAutoSolveLoginChallengeAsync(page);
                }

                if (Waited >= timeoutMs)
                {
                    Program.Logger.Warn($"[AccountBrowser] челлендж не снят за {timeoutMs / 1000} с: «{Short(Challenge)}» - продолжаю");
                    TraceLogin("челлендж не снят за " + (timeoutMs / 1000) + " с");
                    MarkProfileChallenged(Challenge, "челлендж не снят до отправки формы");
                    return;
                }

                await Task.Delay(1500);
                Waited += 1500;
            }
        }
        // После отправки формы ждём сессионную куку. Страницу не перезагружаем: proof-of-work
        // Роблокса считает собственный скрипт страницы (около секунды), после чего цепочка задач
        // идёт дальше (proofofwork → captchav2 → chef). Reload обрывает этот расчёт и запускает
        // цепочку заново — со стороны это выглядит как «бесконечная капча». Пока челлендж висит,
        // виджет кликается несколько раз (если включён AutoSolveCaptcha), а опрос страницы
        // режется до 10 с: каждый evaluate отнимает у расчёта процессорное время.
        // По истечении таймаута профиль с нерешённым челленджем идёт в журнал.
        private async Task WaitForLoginCompletionAsync(Page page, string Username, string Password)
        {
            // Десять минут: captchav2 решает человек в окне, RAM только ждёт куку сессии, не мешая странице.
            const int TimeoutMs = 600000;

            int Waited = 0, Retried = 0, Reloads = 0, Clicks = 0;
            bool Announced = false;
            string Surface = null;
            DateTime LastClick = DateTime.MinValue, LastQuiet = DateTime.MinValue, LastBanner = DateTime.MinValue;

            // Интервал опроса страницы: 1.5 с без челленджа (чтобы не пропустить куку),
            // 10 с при висящем челлендже — proof-of-work считается в основном потоке страницы,
            // и частые evaluate его тормозят.
            int PauseMs = 1500;

            try
            {
                while (Waited < TimeoutMs)
                {
                    await Task.Delay(PauseMs);
                    Waited += PauseMs;

                    // Проверяем не наличие .ROBLOSECURITY, а значение, которого не было до входа.
                    if (await NewSessionCookieAsync(page) != null)
                    {
                        Program.Logger.Info($"Login completed in {Waited / 1000}s, session cookie received.");
                        TraceLogin($"сессия получена через {Waited / 1000} с после отправки");
                        return;
                    }

                    string Challenge = await DetectLoginChallengeAsync(page);

                    if (Challenge != null)
                    {
                        if (!Announced)
                        {
                            Announced = true;
                            Program.Logger.Warn("[AccountBrowser] челлендж на странице логина: «" + Challenge + "» - " +
                                "кликаю чекбокс; если не возьмёт — решите вручную в окне браузера; FunCaptcha требует ключ NopechaKey.");
                            TraceLogin("после отправки на странице челлендж: «" + Short(Challenge) + "»");
                        }

                        if (Challenge != Surface)
                        {
                            Surface = Challenge;
                            Clicks = 0;
                        }

                        if (AutoSolveCaptcha && Clicks < MaxWidgetClicks &&
                            (DateTime.UtcNow - LastClick).TotalMilliseconds >= WidgetClickSpacingMs)
                        {
                            Clicks++;
                            LastClick = DateTime.UtcNow;
                            Program.Logger.Info($"[AccountBrowser] клик по виджету челленджа, попытка {Clicks}/{MaxWidgetClicks}");
                            await TryAutoSolveLoginChallengeAsync(page);
                            continue;
                        }

                        PauseMs = 10000;

                        // Страницу не перезагружаем (см. комментарий к методу); раз в минуту — запись в журнал.
                        if ((DateTime.UtcNow - LastQuiet).TotalMilliseconds >= 60000)
                        {
                            LastQuiet = DateTime.UtcNow;
                            Program.Logger.Info($"[AccountBrowser] челлендж «{Challenge}» висит {Waited / 1000} с — страницу не трогаю, " +
                                $"опрос сокращён до {PauseMs / 1000} с (proof-of-work считает скрипт самой страницы)");
                            TraceLogin($"челлендж висит {Waited / 1000} с, не вмешиваюсь");
                        }

                        continue;
                    }

                    PauseMs = 1500;

                    if (Retried < 2 && (DateTime.UtcNow - LastBanner).TotalMilliseconds >= 15000 && await HasLoginErrorBannerAsync(page))
                    {
                        Retried++;
                        LastBanner = DateTime.UtcNow;
                        Program.Logger.Warn($"Login rejected by anti-bot (generic error banner). Re-submitting (attempt {Retried}/2)...");
                        await ReloadAndResubmitAsync(page, Username, Password);
                    }
                }
            }
            catch
            {
                return; // page/browser was closed - the login flow is already handled elsewhere
            }

            string Still = null;
            try { Still = await DetectLoginChallengeAsync(page); }
            catch { }

            if (Still != null) MarkProfileChallenged(Still, "челлендж висит до таймаута входа");

            Program.Logger.Error("Timed out waiting for login completion / captcha resolution " +
                $"(профиль «{(ActiveProfile != null ? Path.GetFileName(ActiveProfile) : "?")}», перезагрузок {Reloads}, кликов по виджету {Clicks}).");
        }

        // Перезагрузка страницы логина с повторной отправкой. Пауза после навигации — чтобы
        // React успел отрисовать форму: без неё печать уходит в поля, которых уже нет.
        private async Task ReloadAndResubmitAsync(Page page, string Username, string Password)
        {
            try { await page.ReloadAsync(new NavigationOptions { Timeout = 60000 }); }
            catch (Exception ex)
            {
                Program.Logger.Warn("[AccountBrowser] перезагрузка страницы логина не прошла: " + ex.Message.Split('\n')[0]);
            }

            await Task.Delay(5000);

            try
            {
                await FillFieldAsync(page, UsernameField, Username);
                await FillFieldAsync(page, PasswordField, Password);
                await Task.Delay(600);
                await SubmitLoginAsync(page);
            }
            catch (Exception ex)
            {
                Program.Logger.Warn("[AccountBrowser] после перезагрузки форму не переотправил: " + ex.Message.Split('\n')[0]);
            }
        }

        private async void Page_FrameAttached(object sender, FrameEventArgs e)
        {
            if (!AccountManager.General.Exists("NopechaKey")) return;

            string APIKey = AccountManager.General.Get<string>("NopechaKey");

            var Start = DateTime.Now;

            while (string.IsNullOrEmpty(e.Frame.Name) && (DateTime.Now - Start).TotalSeconds < 10)
                await Task.Delay(200);

            if ((DateTime.Now - Start).TotalSeconds > 3) return;

            if (e.Frame.Name == "CaptchaFrame" || e.Frame.Name == "CaptchaFrame2" || e.Frame.Name == "game-core-frame")
            {
                using HttpClient client = new HttpClient();
                try // :|
                {
                    while (browser.IsConnected && !page.IsClosed && !e.Frame.Detached)
                    {
                        await Task.Delay(500);

                        if (e.Frame.QuerySelectorAsync("#app") == null && e.Frame.QuerySelectorAsync("#root") == null) continue;

                        try // :|
                        {
                            var VerifyButton = await e.Frame.QuerySelectorAsync("#home_children_button");
                            var RetryButton = await e.Frame.QuerySelectorAsync("#wrong_children_button");

                            if (VerifyButton == null && await e.Frame.XPathAsync("//*[@id=\"root\"]/div/div[1]/button") is IElementHandle[] VB && VB.Length > 0) VerifyButton = VB[0];

                            if (VerifyButton != null) await VerifyButton.ClickAsync();
                            else if (RetryButton != null) await RetryButton.ClickAsync();

                            var CaptchaImage = await e.Frame.QuerySelectorAsync("#game_challengeItem_image");
                            var TaskElement = await e.Frame.XPathAsync("//*[@id=\"game_children_text\"]/h2");

                            if (CaptchaImage == null && await e.Frame.XPathAsync("//*[@id=\"root\"]/div/div[1]/div/div[3]/div/button[1]") is IElementHandle[] CI && CI.Length > 0) CaptchaImage = CI[0];
                            if (TaskElement.Length < 1) TaskElement = await e.Frame.XPathAsync("//*[@id=\"root\"]/div/div[1]/div/div[1]/h2");

                            if (TaskElement.Length < 1) continue;

                            string TaskString = await e.Frame.EvaluateFunctionAsync<string>("e => e.textContent", TaskElement[0]);

                            if (!string.IsNullOrEmpty(TaskString) && CaptchaImage != null)
                            {
                                string Source = await e.Frame.EvaluateFunctionAsync<string>("e => e.src", CaptchaImage);

                                if (string.IsNullOrEmpty(Source) && await e.Frame.EvaluateFunctionAsync<bool>("e => e instanceof HTMLButtonElement", CaptchaImage))
                                    Source = await e.Frame.EvaluateFunctionAsync<string>("x => new Promise(a=>fetch(x.style.backgroundImage.match(/(?!^)\".*?\"/g)[0].replaceAll('\"', '')).then(e=>e.blob()).then(e=>{const t=new FileReader;t.onload=()=>a(t.result),t.readAsDataURL(e)}))", CaptchaImage);

                                if (string.IsNullOrEmpty(Source)) continue;

                                if (Images.ContainsKey(Source) && !Solved.Contains(Source))
                                {
                                    var Response = await client.GetAsync($"https://api.nopecha.com/?key={APIKey}&id={Images[Source]}");

                                    JObject Data = JObject.Parse(await Response.Content.ReadAsStringAsync());

                                    if (Data.ContainsKey("data") && !Data.ContainsKey("error"))
                                    {
                                        int CorrectIndex = Array.IndexOf(Data["data"].ToObject<bool[]>(), true);
                                        var Correct = await e.Frame.XPathAsync($"//*[@id=\"image{CorrectIndex + 1}\"]/a");

                                        if (Correct.Length < 1)
                                            Correct = await e.Frame.XPathAsync($"//*[@id=\"root\"]/div/div[1]/div/div[3]/div/button[{CorrectIndex + 1}]");

                                        if (Correct != null && Correct.Length > 0)
                                        {
                                            try { await e.Frame.EvaluateExpressionAsync($"var x=document.evaluate('//*[@id=\"image{CorrectIndex + 1}\"]/a', document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;x.style.backgroundColor='#00ff00';x.style.opacity='24%'"); } catch { }
                                            try { await e.Frame.EvaluateExpressionAsync($"var x=document.evaluate('//*[@id=\"root\"]/div/div[1]/div/div[3]/div/button[{CorrectIndex + 1}]', document, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;x.style.opacity='60%';setTimeout(()=>{{temp1.style.opacity = '100%';}},3000);"); } catch { }

                                            if (AccountManager.General.Get<bool>("NopechaAutoSolve")) await Correct[0].ClickAsync();

                                            Solved.Add(Source);
                                        }

                                        await Task.Delay(1800);
                                    }
                                }
                                else
                                {
                                    var Response = await client.PostAsync("https://api.nopecha.com/", JsonContent.Create(new { key = APIKey, type = "funcaptcha", task = TaskString, image_data = new string[] { Source.Substring(23) } }));
                                    Response.EnsureSuccessStatusCode();

                                    JObject data = JObject.Parse(await Response.Content.ReadAsStringAsync());

                                    if (!data.ContainsKey("error") && data.ContainsKey("data"))
                                    {
                                        Images.Add(Source, data?["data"]?.Value<string>() ?? "");

                                        await Task.Delay(500);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
                catch { } // Ignore exceptions
            }
        }

        // Роблокс заводит свою proof-of-work задачу запросами к apis.roblox.com/challenge
        // (например, /challenge/v1/continue).
        private void Page_Request(object sender, RequestEventArgs e)
        {
            try
            {
                if (!ReferenceEquals(sender, page)) return;

                string Url = e.Request?.Url;
                if (Url == null || NetworkChallengeSurface != null) return;

                string Surface = SurfaceOfUrl(Url);
                if (Surface == null) return;

                NetworkChallengeSurface = Surface;

                // Сам по себе запрос ничего не значит: challenge-сервис вызывается и при тихом
                // решении задачи без окна. В журнал идёт только факт обращения.
                Program.Logger.Info($"[AccountBrowser] запрос к challenge-сервису Роблокса «{Surface}» ({Url.Split('?')[0]})");
                TraceLogin($"запрос к антибот-сервису: {Surface}");
            }
            catch { }
        }

        private async void Page_RequestFinished(object sender, RequestEventArgs e)
        {
            try
            {
                Uri Url = new Uri(e.Request.Url);

                // For redirected/aborted requests e.Request.Response can be null (or its body
                // is unavailable); the old unguarded access crashed the UI thread here during
                // the roblox.com login redirect chain.
                var Response = e.Request.Response;

                // Ответ входа пишется всегда, а не только при 200: 403 с «неверный пароль» и 403
                // от антибота для пользователя неразличимы, запись в журнале их различает.
                // Пишутся только запросы, которыми кончается вход: v1/passkey/StartAuthentication
                // страница дёргает при загрузке — это не попытка входа.
                if (Url.Host == "auth.roblox.com" && e.Request.Method == HttpMethod.Post &&
                    (Url.AbsolutePath == "/v2/login" || Url.AbsolutePath == "/v2/signup" ||
                     Url.AbsolutePath.StartsWith("/v2/login/", StringComparison.OrdinalIgnoreCase) ||
                     Url.AbsolutePath.Contains("two-step-verification") ||
                     Url.AbsolutePath.IndexOf("passkey/finishauthentication", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    int Code = Response != null ? (int) Response.Status : 0;

                    Program.Logger.Info($"[AccountBrowser] Ответ на вход: {Url.AbsolutePath} -> HTTP {Code}, " +
                        $"данные запроса: {Short(MaskPassword(e.Request.PostData?.ToString()))}");
                    TraceLogin($"ответ входа: {Url.AbsolutePath} -> HTTP {Code}");
                }

                if (Response != null && Response.Status == HttpStatusCode.OK && e.Request.Method == HttpMethod.Post && Url.Host == "auth.roblox.com")
                {
                    if ((Url.AbsolutePath == "/v2/login" || Url.AbsolutePath == "/v2/signup") && e.Request.PostData != null && Utilities.TryParseJson((string)e.Request.PostData, out JObject LoginData))
                    {
                        if (LoginData?["password"]?.Value<string>() is string password && !string.IsNullOrEmpty(password) && LoginData?["ctype"].Value<string>() is string loginType && loginType.ToLowerInvariant() == "username")
                            Password = password;

                        if ((await page.GetCookiesAsync("https://roblox.com/")).FirstOrDefault(Cookie => Cookie.Name == ".ROBLOSECURITY") is CookieParam Cookie)
                            await FinishLoginAsync(Cookie, $"ответ на {Url.AbsolutePath}");
                    }
                    else if (Regex.IsMatch(Url.AbsolutePath, "/users/[0-9]+/two-step-verification/login") && (await page.GetCookiesAsync("https://roblox.com/")).FirstOrDefault(Cookie => Cookie.Name == ".ROBLOSECURITY") is CookieParam Cookie)
                        await FinishLoginAsync(Cookie, "вход через двухфакторную проверку");
                }
            }
            catch (Exception x) { Program.Logger.Error($"Page_RequestFinished error: {x.Message}"); }
        }

        private async Task AddAccount(CookieParam SecurityToken, string Why = null)
        {
            AccountAdded = true;

            Program.Logger.Info($"[AccountBrowser] добавляю аккаунт по входу ({Why ?? "источник не указан"})");
            TraceLogin("аккаунт добавлен в список");

            if (Proxy == null)
                AccountManager.AddAccount(SecurityToken.Value, Password);
            else
            {
                await page.WaitForNavigationAsync();
                AccountManager.AddAccount(SecurityToken.Value, Password, await page.EvaluateFunctionAsync<string>("() => { return fetch('/my/account/json').then(x=>x.text()); }"));
            }

            Password = null;

            await browser.DisposeAsync();
        }

        public static void CreateGrid(Vector2 Size)
        {
            ScreenGrid = new Dictionary<int, Vector2>();

            for (int x = 0; x < SystemInformation.VirtualScreen.Width; x += (int)Size.X)
                for (int y = 0; y < SystemInformation.VirtualScreen.Height - (Size.Y / 2); y += (int)Size.Y)
                    ScreenGrid.Add(ScreenGrid.Count, new Vector2(x, y));
        }
        // ---------- окружение браузера ----------

        /// <summary>Путь к установленному Chrome (обычный, не for Testing) или null.</summary>
        public static string ResolveInstalledChrome()
        {
            List<string> Candidates = new List<string>();

            // Явное переопределение из BrowserConfig.json приоритетнее всего.
            try
            {
                string ConfigPath = Path.Combine(Environment.CurrentDirectory, "BrowserConfig.json");
                if (File.Exists(ConfigPath))
                {
                    JObject Cfg = JObject.Parse(File.ReadAllText(ConfigPath));
                    string Override = Cfg.Value<string>("ChromeExecutablePath");
                    if (!string.IsNullOrWhiteSpace(Override)) Candidates.Add(Override);
                }
            }
            catch { }

            // Реестр — самый точный источник: путь записывает сам установщик Chrome,
            // в том числе когда Chrome стоит на другом диске.
            try
            {
                using (RegistryKey Base = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey K = Base?.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe"))
                {
                    object V = K?.GetValue(null);
                    if (V is string S && !string.IsNullOrWhiteSpace(S)) Candidates.Add(S);
                }
            }
            catch { }

            // ProgramFiles из 32-битного процесса = "C:\Program Files (x86)", а Chrome обычно
            // лежит в "Program Files" — поэтому переменные окружения и прямые пути обязательны.
            foreach (string Var in new[] { "ProgramW6432", "ProgramFiles", "ProgramFiles(x86)" })
            {
                string V = Environment.GetEnvironmentVariable(Var);
                if (!string.IsNullOrWhiteSpace(V)) Candidates.Add(Path.Combine(V, @"Google\Chrome\Application\chrome.exe"));
            }

            foreach (Environment.SpecialFolder F in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData })
                Candidates.Add(Path.Combine(Environment.GetFolderPath(F), @"Google\Chrome\Application\chrome.exe"));

            Candidates.Add(@"C:\Program Files\Google\Chrome\Application\chrome.exe");
            Candidates.Add(@"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe");

            string Found = Candidates.FirstOrDefault(File.Exists);

            if (Found == null)
                Program.Logger.Warn("[AccountBrowser] установленный Chrome не нашёл; искали по: " + string.Join(" | ", Candidates));

            return Found;
        }

        public static string ProductVersionOf(string Exe)
        {
            try
            {
                string V = FileVersionInfo.GetVersionInfo(Exe).ProductVersion;
                return string.IsNullOrWhiteSpace(V) ? null : V.Split(' ')[0];
            }
            catch { return null; }
        }

        // ---- журнал челленджей профилей ----
        // Роблокс запоминает заподозренный профиль: куки PerimeterX и локальное состояние живут
        // внутри chrome-profile-N. Журнал ведёт счёт челленджей по профилю и по паре IP+профиль;
        // выбор слота идёт по возрастанию счёта.
        private static string ProfileTrustPath => Path.Combine(Environment.CurrentDirectory, "chrome-profile-trust.json");

        private static Dictionary<string, int> ProfileTrustCache;

        private static Dictionary<string, int> LoadProfileTrust()
        {
            if (ProfileTrustCache != null) return ProfileTrustCache;

            try
            {
                if (File.Exists(ProfileTrustPath))
                {
                    Dictionary<string, int> T = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                    foreach (JProperty Prop in JObject.Parse(File.ReadAllText(ProfileTrustPath)).Properties())
                        T[Prop.Name] = Prop.Value.Type == JTokenType.Integer ? Prop.Value.Value<int>() : 0;

                    ProfileTrustCache = T;
                    return ProfileTrustCache;
                }
            }
            catch (Exception ex)
            {
                Program.Logger.Warn("[AccountBrowser] «chrome-profile-trust.json» не читается: " + ex.Message.Split('\n')[0]);
            }

            ProfileTrustCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            return ProfileTrustCache;
        }

        private void MarkProfileChallenged(string Surface, string Why)
        {
            if (string.IsNullOrEmpty(ActiveProfile)) return;

            Dictionary<string, int> Trust = LoadProfileTrust();
            string Key = Path.GetFileName(ActiveProfile);
            int Count = (Trust.TryGetValue(Key, out int Old) ? Old : 0) + 1;

            // Пара IP+профиль — то, что помнит Роблокс; считаем и её, чтобы видеть повторения одного IP.
            if (!string.IsNullOrEmpty(ActiveProxyHost))
            {
                string Pair = "pair:" + Key + "->" + ActiveProxyHost;
                Trust[Pair] = (Trust.TryGetValue(Pair, out int OldPair) ? OldPair : 0) + 1;
            }
            Trust[Key] = Count;

            try { File.WriteAllText(ProfileTrustPath, JsonConvert.SerializeObject(Trust, Formatting.Indented)); }
            catch (Exception ex)
            {
                Program.Logger.Warn("[AccountBrowser] журнал профилей не записан: " + ex.Message.Split('\n')[0]);
            }

            Program.Logger.Warn($"[AccountBrowser] профиль «{Key}» получил челлендж «{Surface}» ({Why}) — случай {Count}{(string.IsNullOrEmpty(ActiveProxyHost) ? "" : ", прокси " + ActiveProxyHost)}; " +
                (Count >= BurnedProfileLimit
                    ? "слот считаю использованным, следующий аккаунт пойдёт на другой"
                    : "учитываю при выборе слота"));
        }

        // Формат строки в proxies.txt: [протокол://]ip:port@user:pass; креды идут после '@',
        // в журнал берём только левую часть.
        public static string ProxyHostOf(string Line)
        {
            if (string.IsNullOrWhiteSpace(Line)) return null;

            string S = Line.Trim();
            int P = S.IndexOf("://");
            if (P >= 0) S = S.Substring(P + 3);

            int A = S.IndexOf('@');
            if (A >= 0) S = S.Substring(0, A);

            return S;
        }

        static string ProfileDirFor(int Index, bool InstalledChromeEngine) =>
            Path.Combine(Environment.CurrentDirectory,
                "chrome-profile-" + (Index < 0 ? 0 : Index % 8) + (InstalledChromeEngine ? "" : "-cft"));

        // Порядок слотов: родной слот аккаунта, затем остальные по возрастанию числа челленджей
        // (счётчики в журнале профилей). Для нового аккаунта (Index < 0) родного слота нет —
        // Сразу порядок по челленджам; раньше новый аккаунт всегда попадал на chrome-profile-0,
        // даже когда на нём уже было много челленджей.
        static List<string> ProfileCandidates(int Index, bool InstalledChromeEngine)
        {
            Dictionary<string, int> Trust = LoadProfileTrust();

            int Burns(string Dir)
            {
                return Trust.TryGetValue(Path.GetFileName(Dir), out int N) ? N : 0;
            }

            List<string> All = Enumerable.Range(0, 8)
                .Select(i => ProfileDirFor(i, InstalledChromeEngine))
                .Distinct()
                .ToList();

            List<string> Order = new List<string>();
            bool AllBurned = All.All(d => Burns(d) >= BurnedProfileLimit);
            string Home = ProfileDirFor(Index, InstalledChromeEngine);

            if (Index >= 0 && (AllBurned || Burns(Home) < BurnedProfileLimit)) Order.Add(Home);

            lock (ProfilesGate)
            {
                foreach (string P in All.Where(d => !Order.Contains(d) && !ProfilesInUse.Contains(d))
                            .OrderBy(Burns)
                            .ThenBy(d => d))
                    Order.Add(P);

                foreach (string P in All.Where(d => !Order.Contains(d)).OrderBy(Burns).ThenBy(d => d))
                    Order.Add(P);
            }

            if (Order.Count > 1 || Burns(Home) >= BurnedProfileLimit)
                Program.Logger.Info("[AccountBrowser] порядок профилей: " +
                    string.Join(", ", Order.Select(d => Path.GetFileName(d) + ":" + Burns(d))));

            return Order;
        }
        private const string SubmitPickerJs = @"() => {
            const norm = (s) => (s || '').replace(/\s+/g, ' ').trim();
            const vis = (e) => {
                let n = e;
                while (n && n.nodeType === 1) {
                    const s = window.getComputedStyle(n);
                    if (s.display === 'none' || s.visibility === 'hidden' || parseFloat(s.opacity) < 0.05) return false;
                    const q = n.getBoundingClientRect();
                    if (q.width < 4 || q.height < 4) return false;
                    n = n.parentElement;
                }
                return true;
            };

            const NAME = /^(log ?in|signin|sign in|log in|войти|continue|next|submit|продолжить|дальше)$/i;
            const cands = [];
            const byId = document.querySelector('#login-button');
            if (byId) cands.push(byId);
            cands.push(...document.querySelectorAll('button, [role=button], input[type=submit], a[type=submit]'));

            let best = null, bestArea = 0, prefer = null;
            const info = [];

            for (const el of cands) {
                if (!el || !vis(el)) continue;

                let t = norm(el.tagName === 'INPUT' ? (el.value || '') : (el.innerText || el.textContent || ''));
                if (!t) t = norm(el.getAttribute('aria-label') || el.getAttribute('title') || '');
                if (info.length < 14) info.push(t.slice(0, 24));

                const isId = el.id === 'login-button';
                if (!isId && !NAME.test(t) && !/(log ?in|sign ?in|войти)/i.test(t)) continue;
                if (el.querySelector && el.querySelector('button, a, [role=button], input, select, textarea')) continue;
                if (isId) prefer = el;

                const r = el.getBoundingClientRect();
                const area = r.width * r.height;
                if (!best || area < bestArea) { best = el; bestArea = area; }
            }

            if (prefer) best = prefer;
            if (!best) return JSON.stringify({ ok: false, buttons: info.join(' / ') });

            best.scrollIntoView({ block: 'center' });
            const r2 = best.getBoundingClientRect();

            return JSON.stringify({
                ok: true,
                x: Math.round(r2.left + r2.width / 2),
                y: Math.round(r2.top + r2.height / 2),
                tag: best.tagName.toLowerCase(),
                id: best.id || '',
                text: norm(best.tagName === 'INPUT' ? (best.value || '') : (best.innerText || best.textContent || '')).slice(0, 40),
                buttons: info.join(' / ')
            });
        }";

        private async Task<bool> SubmitLoginAsync(Page page)
        {
            JObject Spot = null;

            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    // Строкой, а не объектом: см. комментарий про PuppeteerSharp 20 выше.
                    string Raw = await page.EvaluateFunctionAsync<string>(SubmitPickerJs);
                    Spot = string.IsNullOrEmpty(Raw) || Raw == "null" ? null : JObject.Parse(Raw);
                }
                catch (Exception ex)
                {
                    Program.Logger.Warn($"[AccountBrowser] пикер кнопки отправки упал: {ex.Message.Split('\n')[0]}");
                    Spot = null;
                }

                if (Spot != null) break;
                await Task.Delay(1000);
            }

            if (Spot == null || !Spot.Value<bool>("ok"))
            {
                Program.Logger.Warn("[AccountBrowser] кнопку отправки формы не нашёл — видимые кнопки страницы: «" +
                    (Spot?.Value<string>("buttons") ?? "<пусто>") + "» — жду ручного нажатия");
                await DumpLoginPageAsync(page);
                return false;
            }

            Program.Logger.Info($"[AccountBrowser] отправляю форму кнопкой <{Spot.Value<string>("tag")} id='{Spot.Value<string>("id")}'> «{Spot.Value<string>("text")}»");

            try
            {
                await ((IPage)page).Mouse.ClickAsync(Spot.Value<int>("x"), Spot.Value<int>("y"));
                return true;
            }
            catch (Exception ex)
            {
                Program.Logger.Warn($"[AccountBrowser] клик по кнопке отправки не прошёл: {ex.Message}");
                return false;
            }
        }

        private bool PageDumped = false;

        // Инвентарь страницы логина для журнала: поля, кнопки, заголовок, адрес.
        private const string PageDumpJs = @"() => {
            const norm = (s) => (s || '').replace(/\s+/g, ' ').trim().slice(0, 46);
            const pick = (e) => ({
                tag: e.tagName.toLowerCase(),
                id: e.id || '',
                name: e.getAttribute('name') || '',
                type: e.getAttribute('type') || '',
                ph: norm(e.getAttribute('placeholder')),
                aria: norm(e.getAttribute('aria-label')),
                cls: norm(e.className).slice(0, 50),
                shown: e.getBoundingClientRect().width > 4 && e.getBoundingClientRect().height > 4,
            });
            const out = { url: location.href, title: document.title, inputs: [], buttons: [] };
            for (const e of document.querySelectorAll('input, textarea, [contenteditable=true]'))
                if (out.inputs.length < 10) out.inputs.push(pick(e));
            for (const e of document.querySelectorAll('button, [role=button], input[type=submit], a[href]')) {
                if (out.buttons.length >= 10) break;
                const p = pick(e);
                p.text = norm(e.innerText || e.value);
                out.buttons.push(p);
            }
            return JSON.stringify(out);
        }";

        /// <summary>
        /// Дамп страницы логина в журнал (поля, кнопки, заголовок, адрес): разметка Роблокса
        /// меняется чаще, чем селекторы, и по факту нужен список атрибутов. Печатается один раз
        /// за попытку входа.
        /// </summary>
        private async Task DumpLoginPageAsync(Page page)
        {
            if (PageDumped) return;

            PageDumped = true;

            try
            {
                string Dump = await page.EvaluateFunctionAsync<string>(PageDumpJs);

                if (string.IsNullOrEmpty(Dump)) return;

                JObject D = JObject.Parse(Dump);

                Program.Logger.Warn("[AccountBrowser] страница логина сейчас: " +
                    $"{D.Value<string>("url")} «{D.Value<string>("title")}»; " +
                    $"поля: {D["inputs"]?.ToString(Formatting.None) ?? "[]"}; " +
                    $"кнопки: {D["buttons"]?.ToString(Formatting.None) ?? "[]"}");
            }
            catch (Exception ex)
            {
                Program.Logger.Warn($"[AccountBrowser] дамп страницы логина не снят: {ex.Message.Split('\n')[0]}");
            }
        }

    }

    internal class CefBrowser : Form
    {
        public static CefBrowser Instance
        {
            get
            {
                BrowserForm ??= new CefBrowser();

                return BrowserForm;
            }
        }
        private static CefBrowser BrowserForm;
        public ChromiumWebBrowser browser { get; private set; }
        public bool BrowserMode = false;
        private string Password;

        private CefBrowser(string Url = "https://roblox.com/")
        {
            if (!Directory.Exists(Path.Combine(Environment.CurrentDirectory, "x86"))) throw new DirectoryNotFoundException("Unable to locate CefSharp dependency folder");
            if (!File.Exists(Path.Combine(Environment.CurrentDirectory, "x86", "CefSharp.dll"))) throw new FileNotFoundException("Unable to locate CefSharp.dll");

            Size = new System.Drawing.Size(880, 740);

            FormClosing += (s, e) =>
            {
                e.Cancel = true;
                Hide();
                Cef.GetGlobalCookieManager().DeleteCookies();
            };

            AccountManager.SetDarkBar(Handle);

            browser = new ChromiumWebBrowser(Url);
            browser.AddressChanged += OnNavigated;
            browser.FrameLoadEnd += OnPageLoaded;

            Controls.Add(browser);
        }

        public void Login()
        {
            Cef.GetGlobalCookieManager().DeleteCookies();
            
            BrowserMode = false;

            browser.Load("https://roblox.com/login");

            Show();
        }

        public void EnterBrowserMode(Account account, string URL = null)
        {
            Cef.GetGlobalCookieManager().SetCookie("https://roblox.com", new CefSharp.Cookie()
            {
                Name = ".ROBLOSECURITY",
                Domain = ".roblox.com",
                Expires = DateTime.Now.AddYears(1),
                HttpOnly = true,
                Secure = true,
                Value = account.SecurityToken
            });

            BrowserMode = true;

            browser.Load(URL ?? "https://roblox.com/home");

            Show();
        }

        private async void OnNavigated(object sender, AddressChangedEventArgs args)
        {
            Program.Logger.Info($"Browser Navigated to {args.Address}"); // someone has an issue where they land on a home page and nothing happens

            string url = args.Address;

            if (url.Contains("/home") && !BrowserMode)
            {
                var cookieManager = Cef.GetGlobalCookieManager();

                await cookieManager.VisitAllCookiesAsync().ContinueWith(t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion)
                    {
                        List<CefSharp.Cookie> cookies = t.Result;

                        CefSharp.Cookie RSec = cookies.Find(x => x.Name == ".ROBLOSECURITY");

                        if (RSec != null)
                        {
                            AccountManager.AddAccount(RSec.Value, Password);

                            Cef.GetGlobalCookieManager().DeleteCookies();

                            this.InvokeIfRequired(() => Hide());
                        }

                        Password = string.Empty;
                    }
                });
            }
        }

        private void OnPageLoaded(object sender, FrameLoadEndEventArgs args)
        {
            Task.Factory.StartNew(async () =>
            {
                await Task.Delay(200);

                while (Visible && args.Url == browser.Address)
                {
                    JavascriptResponse response = await browser.EvaluateScriptAsync("document.getElementById('login-password').value");

                    if (!response.Success)
                        response = await browser.EvaluateScriptAsync("document.getElementById('signup-password').value");

                    if (response.Success)
                        Password = (string)response.Result;

                    await Task.Delay(50);
                }
            });

            browser.ExecuteScriptAsyncWhenPageLoaded(@"document.body.classList.remove(""light-theme"");document.body.classList.add(""dark-theme"");");
        }

    }

    internal class BrowserConfig
    {
        public Dictionary<string, string> PreNavigateActions;

        public List<string> PreNavigateScripts;
        public List<string> PostNavigateScripts;

        public List<string> CustomArguments;
    }
}