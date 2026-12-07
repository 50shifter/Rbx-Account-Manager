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
        // Интерактивный ли путь (человек нажал «Добавить») или автоматический (список
        // «логин:пароль», планировщик). Отказ Роблокса показываем только первому: в пакете из
        // десятка аккаунтов окно на каждый отказ — не помощь, а помеха, там всё в журнале.
        public bool Interactive;
        // Профиль, на котором реально поднялся этот браузер (нужен, чтобы слот не отдавали
        // дважды: Chrome на Windows держит профиль своим мьютексом и второй запуск просто
        // умирает с "Failed to launch browser!").
        public string ActiveProfile;
        // Хост прокси, через который реально поехал этот браузер (для журнала пар).
        public string ActiveProxyHost;
        // Поля логина на обоих вариантах страницы Роблокса: старый с #login-username и
        // новый, где id полей другие (name/тип).
        // Политика обращения с интерактивной капчей. Бесконечный клик по виджету только
        // плодит задачи: FunCaptcha/PerimeterX на каждый клик выдаёт новую картинку, и
        // со стороны это выглядит как «вечный цикл капчи» (19.11 18:11:22 RAM долбил
        // «px-widget» каждые 1,5 с до самого таймаута). В Keeper это отработано иначе:
        // пару попыток — потом свежая страница и другой профиль, а не клики вечно.
        private const int MaxWidgetClicks = 2;

        // Автоклик по капче выключен по умолчанию. Замер 05.12.2026 (harness/envprobe, чистый
        // браузер, свежий профиль): ступень captchav2 выставляется аккаунту и IP даже когда
        // браузер чист, и это ВИДИЖЕТ-для-рук виджет; Роблоксов собственный proof-of-work
        // страница решает сама за ~1 с до него. Автоклик по такому виджету ломает его же
        //(payload привязан к клиенту) — пользователь видит «прошёл капчу — PLEASE TRY AGAIN»
        // и по кругу. Включается только осознанно: AutoSolveCaptcha=true в RAMSettings.ini.
        private static bool AutoSolveCaptcha
        {
            get
            {
                return AccountManager.General.Exists("AutoSolveCaptcha") &&
                       AccountManager.General.Get<bool>("AutoSolveCaptcha");
            }
        }
        private const int WidgetClickSpacingMs = 20000;
        private const int BurnedProfileLimit = 5;

        private const string UsernameField = "#login-username, input[name='username'], input[type='text'][id*='username' i]";
        private const string PasswordField = "#login-password, input[name='password'], input[type='password']";

        // Сколько ждём, пока поле освободится (оверлей снимут) и пока им можно будет бить
        // мышью. Прежний путь вёл себя иначе: el.ClickAsync сам прокручивает поле в область
        // видимости, и если поле закрыто оверлеем Роблокса (прокрутка страницы при этом
        // lock'нута), он ждёт 180 с молча — это и есть «заедает». Замерено 03.12.2026 на
        // профиле chrome-profile-0: TimeoutException "Timeout of 180000 ms exceeded" внутри
        // ElementHandle.ClickAsync <- ScrollIntoViewIfNeeded <- IsIntersectingViewport.
        private const int FieldWaitMs = 20000;
        private const int PollMs = 700;

        // ---------- журнал одной попытки входа ----------
        // Каждый проход входа пишется в два места: общий log.txt (Program.Logger) и
        // login-debug.log (LoginTrace — тот же компактный трейс, что ведёт HTTP-вход).
        // Раньше браузерный вход не написал в login-debug.log ни строки: файла даже не
        // создавалось, и «на каком шаге встал вход» было неоткуда взять.
        private string LoginTag = "вход";
        private DateTime LoginStartUtc = DateTime.MinValue;
        private bool SessionSeen;           // сессионная кука появилась — вход состоялся
        private bool AccountAdded;          // аккаунт уже добавлен, второй раз не добавляем
        private readonly HashSet<string> PreLoginSessionCookies = new HashSet<string>();
        private string NetworkChallengeSurface;

        private void BeginLoginTrace(string Username)
        {
            // Один объект AccountBrowser = одна попытка входа. Время начала ставится ровно один
            // раз, чтобы записи из Login() и из LoginTask шли в одной шкале.
            if (LoginStartUtc == DateTime.MinValue) LoginStartUtc = DateTime.UtcNow;

            LoginTag = "вход " + (string.IsNullOrEmpty(Username) ? "без данных (печатают в окне)" : Username);
        }

        /// <summary>Одна строка журнала попытки входа: время с начала попытки + что произошло.</summary>
        private void TraceLogin(string Message)
        {
            // Вне попытки входа (например из обработчика закрытия окна браузера для существующего
            // аккаунта) отсчитывать не от чего — пишем строку без времени.
            if (LoginStartUtc == DateTime.MinValue)
            {
                LoginTrace.Line(LoginTag, Message);
                return;
            }

            LoginTrace.Line(LoginTag, $"(+{Math.Round((DateTime.UtcNow - LoginStartUtc).TotalSeconds)}с) {Message}");
        }

        // ---------- «что сейчас на экране» ----------
        // Роблокс закрывает форму сам: страница дёргает apis.roblox.com/challenge/... и
        // рисует задачу proof-of-work в iframe с srcdoc — URL у такого кадра «about:srcdoc».
        // Прежние детекторы смотрели на URL кадров и на чужие виджеты (PerimeterX,
        // reCaptcha, Turnstile), поэтому своего челленджа не видели вовсе: SurfaceOfUrl
        // знает «challenge.roblox.com» и «pow-puzzle», но не «apis.roblox.com/challenge»,
        // а DOM-запрос искал только чужие селекторы. Плюс текст самой страницы не помогает:
        // подпись задачи живёт внутри srcdoc-кадра и в innerText основного документа его нет.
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
        /// Снимок страницы входа: вариант страницы, чем закрыта форма, можно ли бить по полям.
        /// null — страницу уже не прочитать (закрылась/переехала).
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
        /// Точка поля, по которой можно бить настоящей мышью: поле в области видимости и
        /// ничем не перекрыто. Если поле просто уехало за экран — сами подводим его
        /// scrollIntoView (без el.ClickAsync, который на это же и вешается). Ждём не больше
        /// BudgetMs, и если не дождались — честно пишем, что поле закрыло.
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

                // Уехали за экран без оверлея — подводим сами; с lock'нутой прокруткой это
                // всё равно не сработает, и мы не делаем вид, что стараемся.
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
        /// Свой челлендж Роблокса по его srcdoc-кадру: по URL его не найти, поэтому читаем сам
        /// кадр. null — такого кадра нет.
        /// </summary>
        private async Task<string> ChallengeFrameAsync(Page page)
        {
            try
            {
                foreach (Frame F in page.Frames)
                {
                    string U = F.Url ?? "";

                    // Кадр с задачей бывает либо srcdoc (тогда URL вообще ничего не говорит),
                    // либо на адресе роблоксовского challenge-сервиса.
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

            // Убитый вместе с приложением Chrome оставляет в профиле exit_type=Crashed, и при
            // следующем запуске поверх окна висит пузырь «Chrome неправильно закрылся» с
            // предложением восстановить вкладки. Флаг известен Chrome с 113 версии, а неизвестный
            // флаг Chrome молча игнорирует — риск нулевой.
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
                // Порядок в пуле: раньше Proxies.OrderBy(...) никуда не присваивался
                // (результат LINQ просто выбрасывался), и каждый новый аккаунт получал ПЕРВУЮ
                // строку proxies.txt. В связке с тем, что профиль тоже всегда брался первый,
                // Роблокс видел одну и ту же пару IP+профиль и держал её в капче по кругу.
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
                        "браузер пойдёт напрямую, то есть с IP машины");
            }

            var Options = new LaunchOptions
            {
                Headless = false,
                DefaultViewport = null,
                Args = Args.ToArray(),
                // AcceptInsecureCerts тянет --ignore-certificate-errors: служебный флаг отладки,
                // у roblox.com сертификат настоящий, нам он ничего не даёт, а браузер выделяет.
                AcceptInsecureCerts = false,
                // Persistent, per-slot profile (8 rotating slots): PerimeterX/Cloudflare trust cookies and
                // localStorage survive restarts, so the (IP, profile) pair builds reputation and gets
                // challenged less often. Stale Roblox sessions are cleared in LoginTask before the
                // login page loads.
                // Про набор аргументов по умолчанию. Замер 04.12.2026 (harness/flag_probe.exe,
                // командная строка реального процесса Chrome): IgnoreDefaultArgs=true в 20.2.6
                // набор НЕ убирает — все 23 флага уходят в Chrome всё равно. Режет их только
                // IgnoredDefaultArgs, и режет ровно по совпадению строки. Поэтому здесь лежит
                // то, от чего толку нет либо вред есть; остальное оставлено намеренно:
                // --disable-background-timer-throttling и --disable-backgrounding-occluded-windows
                // держат окно входа в тонусе, пока оно underneath (Роблоксову proof-of-work нужно
                // считать, а не спать), --disable-sync и --disable-extensions не поднимают в
                // служебном профиле пузыри «включите расширения» и «войдите в Google».
                IgnoreDefaultArgs = true,
                IgnoredDefaultArgs = new[]
                {
                    // ГЛАВНЫЙ ПРИЗНАК АВТОМАТИЗАЦИИ. Снят замером 05.12.2026: в командной
                    // строке реального Chrome, которого поднимает RAM, этот флаг присутствовал
                    // (набор по умолчанию Puppeteer, IgnoreDefaultArgs=true его не убирает).
                    // Именно он даёт Chrome плашку «Chrome находится под управлением
                    // автоматизированного тестового ПО» и navigator.webdriver=true, и именно
                    // его Роблокс видит: в той же сессии его сервисам уходил 403
                    // (rotating-client-service/v1/register, v2/captcha, /submit), а CSP
                    // страницы запрещал blob:-воркер, на котором считается proof-of-work —
                    // отсюда «VERIFY YOU ARE A HUMAN» и «PLEASE TRY AGAIN» по кругу.
                    "--enable-automation",
                    // Из-за него Chrome вешает на окно «вы используете неподдерживаемый флаг
                    // командной строки: --enable-blink-features=IdleDetection» (скриншот
                    // 04.12.2026) и он же явный признак автоматизации.
                    "--enable-blink-features=IdleDetection",
                    // Подменяет настоящий цветовой профиль монитора на sRGB — видно и в
                    // скриншоте окна, и в отпечатке canvas.
                    "--force-color-profile=srgb",
                    // Мёртвый флаг: Chrome перестал его понимать ещё в 63-й. Выглядит как
                    // «это автоматизация», не делает ничего.
                    "--disable-infobars",
                    // Пустое значение.
                    "--enable-features=",
                    // Keychain и password-store — macOS/Linux, на Windows пустое место.
                    "--use-mock-keychain",
                    "--password-store=basic",
                    // Деление памяти /dev/shm — тоже Linux.
                    "--disable-dev-shm-usage",
                    // Их набор отключаем целиком и ставим свой, со своим списком ниже: Chrome
                    // из повторяющегося флага берёт первое вхождение, так что переопределить
                    // его можно только убрав их.
                    "--disable-features=Translate,AcceptCHFrame,MediaRouter,OptimizationHints,ProcessPerSiteUpToMainFrameThreshold",
                },
            };

            // Свой --disable-features: тот же набор плюс TranslateUI — иначе поверх окна входа
            // всплывает «Перевести эту страницу?» (страница английская, интерфейс русский).
            // Одного Translate для этого пузыря мало, замерено на Chrome 158.
            if (!Args.Any(a => a.StartsWith("--disable-features=")))
                Args.Add("--disable-features=Translate,TranslateUI,AcceptCHFrame,MediaRouter," +
                         "OptimizationHints,ProcessPerSiteUpToMainFrameThreshold");

            // Отпечаток снимаем настоящий, а не «стелс»: замерен на этой машине
            // (harness/fp_probe.exe) — 5 настоящих плагинов, languages ru-RU/ru/en-US/en,
            // GPU-рендерер ANGLE (NVIDIA RTX 2060 SUPER), UA-CH соответствует UA.
            //
            // Уточнение к прежней записи: «чистый запуск даёт webdriver=false» неверно. Замер
            // 04.12.2026 (harness/flag_probe.exe): тот же запуск без
            // --disable-blink-features=AutomationControlled даёт navigator.webdriver=true; с ним —
            // false с нативным геттером. Снятие --enable-automation само по себе webdriver не
            // обнуляет, так что флаг оставляем. Скрипты StealthPlugin поверх этого перечисляет
            // ниже — они портят настоящий отпечаток. StealthPlugin же со
            // значениями по умолчанию перезаписывает всё это приближениями 2021 года: languages ->
            // en-US/en (а Accept-Language остаётся русский - расхождение заголовка и DOM),
            // hardwareConcurrency -> 4 (реально 12), WebGL-рендерер -> «Intel Iris OpenGL Engine»
            // (реально NVIDIA), плюс добавляет chrome.runtime/chrome.csi/chrome.loadTimes, которых в
            // настоящем браузере без расширений нет, и оборачивает нативные свойства в Proxy. Все
            // этих заплаток - обход.Headless-Chrome, которого мы не используемся: окно настоящее,
            // браузер настоящий. Роблоксу хватает противоречий между полями отпечатка.
            bool Stealth = AccountManager.General.Exists("StealthPlugin") && AccountManager.General.Get<bool>("StealthPlugin");

            // Какой движок поднимать. По живым фактам: раньше RAM всегда брал скачанный
            // PuppeteerSharp-овский Chrome for Testing (в %LOCALAPPDATA%\PuppeteerSharp\Chrome
            // лежат 119.0.6045.105, 124.0.6367.201 и 138.0.7204.101; Last Version у всех
            // chrome-profile-* = 138.0.7204.101, то есть вживую ездили на 138). Это всё-таки
            // "Chrome for Testing": отдельный билд, у него свои UA-CH бренды и он отстаёт от
            // установленного в системе Chrome (здесь 157). Антиботу Роблокса хватает и самого
            // факта, и расхождений в подсказках движка.
            //
            // Порядок: сначала установленный Chrome (обычный, живой версии, подсказки уже
            // согласованы между собой), при любой неудаче — привычный CfT. PuppeteerSharp тут
            // версии 20.2.6, и гарантировать, что он договорится по CDP с Chrome 157, нельзя,
            // поэтому запасной вариант обязателен.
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

                // Слот профиля: раньше добавление аккаунта (Index = -1) всегда брал
                // chrome-profile-0, и если браузер нулевого аккаунта был открыт, второй Chrome
                // на том же профиле мгновенно умирал ("Failed to launch browser!" в log.txt
                // 19.11 16:56:13 и 16:56:43). Теперь родной слот первый в очереди, за ним все
                // свободные, и при неудаче пробуем следующий.
                //
                // Профили разделены по движку: Chrome отказывается открывать профиль, который
                // последний раз трогал более новый Chrome. Значит если 157-й профиль поднимет и
                // что-то сорвётся, запасной CfT на него уже не сядет — для него свои слоты
                // (chrome-profile-N-cft), чистые.
                foreach (string Profile in ProfileCandidates(Index, Exe != null))
                {
                    Options.UserDataDir = Profile;

                    Browser B = null;

                    try
                    {
                        B = Stealth
                            ? (Browser)await new PuppeteerExtra().Use(new StealthPlugin()).LaunchAsync(Options)
                            : (Browser)await Puppeteer.LaunchAsync(Options);

                        // Заодно проверяем, что CDP живой: если бы движок не говорил с
                        // PuppeteerSharp, узнали бы об этом только через минуту таймаутов.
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
                        // неубитый Chrome после неудачной попытки остался бы висеть окном на столе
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

            // Кто убил окно входа — из журнала раньше было неоткуда узнать: окно пропадало, а в
            // log.txt не было ни строки. Process.Exited даёт код возврата, по нему видно,
            // убили ли процесс (код из TerminateProcess) или Chrome вышел сам.
            try
            {
                Process Proc = browser.Process;

                if (Proc != null)
                {
                    Proc.EnableRaisingEvents = true;

                    Proc.Exited += (s, e) =>
                    {
                        // ExitCode бывает недоступен, если PuppeteerSharp уже освободил объект
                        // процесса в своём обработчике — выдумывать за него код не будем.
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

            // Подсказки движка (sec-ua / navigator.userAgentData) правим ТОЛЬКО когда сидим на
            // Chrome for Testing: у установленного Chrome UA и UA-CH уже согласованы между
            // собой, и любая подмена наоборот добавляет расхождение.
            //
            // Раньше вызов всегда падал: CDP требует у каждого элемента fullVersionList И
            // brand, И version, и И fullVersion - передавали только fullVersion, отсюда
            // "Failed to deserialize params.userAgentMetadata.fullVersionList.version -
            // BINDINGS: mandatory field missing" в log.txt (18.10, 03.11, 19.11). То есть
            // весь блок «согласования UA» не работал ни разу.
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
            // Основной путь — чистый HTTP: тот же POST /v2/login, который делает страница входа,
            // но без окна браузера. Ни профиля, ни очереди слотов, ни задачи «verify you are
            // human», ни пузырей Chrome — то есть никакого «окружения», которое надо учитывать.
            //
            // Сделан основным 04.12.2026 после замера боевым кодом этого приложения с этой
            // машины (harness/httpprobe/HttpProbe.exe): Роблокс отвечает по существу —
            // «403 code=1 Incorrect username or password» за 780-980 мс, заголовков
            // rblx-challenge-* нет, доказательство работы и attestation не требуются. До этого
            // он был выключен по умолчанию только потому, что ни одного входа ним не проверялось.
            //
            // Вернуть прежнее поведение: HttpLogin=false в RAMSettings.ini.
            // По умолчанию вход — кнопкой Log In в окне браузера (запрос пользователя
            // 05.12.2026): RAM только заполняет поля и жмёт кнопку доверенным кликом, дальше
            // страница и человек делают всё сами, эндпоинты Роблокса RAM не дёргает.
            // Чистый HTTP остался как явный быстрый_lane: HttpLogin=true в RAMSettings.ini —
            // он добавляет аккаунт без окна за ~1 с, но упирается в ступень captchav2.
            BeginLoginTrace(Username);

            // Единственный путь входа — встроенный браузер WebView2 (Edge-рантайм) без
            // отладочного протокола: запрос пользователя 05.12.2026 «запускай только его».
            // Ветки Chrome+CDP и чистого HTTP из входа убраны: капча и инфобар «управляет
            // автоматическое тестовое ПО» приходили именно от них.
            TraceLogin("движок: встроенный браузер WebView2, без отладочного протокола");

            // Свой каталог user-data для Edge-рантайма: папка chrome-profile-N содержит
            // раскладку Chrome, WebView2 её не понимает и плодит ошибки.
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
                    // снимается за десятки секунд (факт 07.12.2026: Quicfr0755 дважды отбит,
                    // третий заход тем же логином прошёл). Ждём и повторяем.
                    for (int Try = 1; Try <= 2 && Added == null; Try++)
                    {
                        TraceLogin("Роблокс пока не принял куку сессию по данным аккаунта (видимо, лок /not-approved) — повтор через 15 с…");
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
                        TraceLogin("Роблокс не принял куку сессии — аккаунт НЕ добавлен (Account.Valid=false)");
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
        /// Вход без браузера. true — аккаунт добавлен (или добавиться не мог: Роблокс отверг
        /// сами данные), false — нужен браузер, чтобы человек довёл вход сам.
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
        /// Одна реплика человеку о том, что вход не удался. Молча проигрывать отказ в пути,
        /// где человек нажал кнопку и ждёт аккаунт в списке, — самый скверный вариант:
        /// в журнале запись есть, на экране нет ничего.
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

            // Значения сессионных кук ДО входа. Дальше признаком удачного входа служит «появилась
            // .ROBLOSECURITY, которой не было», а не конкретный POST на auth.roblox.com/v2/login: по
            // POST удачный вход ловился только когда его сделали паролем. Одноразовый код, passkey или
            // вход по QR уходят на другие адреса (/v2/login/verification, v1/passkey/FinishAuthentication)
            // — аккаунт молча не добавлялся, и в журнале не было ни строки.
            await SnapshotSessionCookiesAsync(page);

            // Дальше за этим окном следит WatchLoginCompletionAsync — до новой куки, до закрытия окна
            // или до таймаута. Здесь её не ждём: человек печатает медленно, а кнопка «Добавить» должна
            // остаться живой — с заевшим окном хочется открыть второе, а не ждать чужого таймаута.
            _ = Task.Run(() => WatchLoginCompletionAsync(page));

            // If an anti-bot challenge is already on screen (very risky IP), the modal blocks the
            // form - wait for it to be solved before filling anything.
            await WaitForChallengeAsync(page, 120000);

            await page.EvaluateExpressionAsync(@"document.body.classList.remove(""light-theme"");document.body.classList.add(""dark-theme"");");

            JObject Form = await ScreenStateAsync(page, UsernameField, PasswordField);

            if (Form != null)
            {
                // Вариант страницы входа пишется в журнал всегда: Роблокс держит два разных макета
                // (новый «Sign in» и старый «Login to Roblox» с Quick Sign-in), и по этой записи видно,
                // какую именно страницу поймал этот профиль.
                Program.Logger.Info($"[AccountBrowser] Страница входа: {DescribeScreenState(Form)}");
                TraceLogin("страница: " + DescribeScreenState(Form));
            }

            if (string.IsNullOrEmpty(Username) || string.IsNullOrEmpty(Password))
            {
                // Данные не передали: форму оставляем для ручного ввода, аккаунт добавит
                // WatchLoginCompletionAsync по новой сессионной куке. Раньше здесь вместо этого
                // писалось «Login fields could not be filled reliably (user: True, pass: True)» —
                // ложная ошибка, потому что пустые поля считались заполненными «по определению».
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
        /// В теле запроса входа пароль лежит открытым текстом. В журнал он попадает masking
        /// тем же способом, что и заголовки с куками в Account.Headers: иначе смысл шифрования
        /// AccountData.json теряется.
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
        /// Сессионная кука, которой не было до входа. Она и есть признак удачного входа — каким бы
        /// способом этот вход ни сделали (пароль, код из почты, passkey, QR).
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
        /// Следит за открытым окном входа до конца: до новой сессионной куки, до закрытия окна или до
        /// таймаута. Именно этой слежки не хватало — окно стояло, а приложение больше о нём ничего не
        /// знало: ни записей, ни результата.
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
                        // Page_RequestFinished — да этому запросу пару секунд на ответ: кука
                        // появляется почти одновременно с ним, и без паузы аккаунт иной раз
                        // добавлялся без пароля.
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
        /// Добавляем аккаунт ровно один раз — неважно, кто первый заметил удачный вход: ответ запроса
        /// входа или появившаяся кука.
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

        // Ввод в форму логина. Прежний способ (нативный сеттер value + dispatched 'input'
        // событие) оставляет в DOM событие с isTrusted=false: антибот Роблокса смотрит ровно
        // на это, и поле выглядит заполненным роботом ещё до отправки. Плюс у Роблокса за
        // недоверенный ввод падает доверие к сессии -> лишний челлендж на Kapch.
        // Теперь: реальный клик по полю, снятие содержимого тройным кликом + Delete, и печать настоящими
        // клавишами через CDP Input.dispatchKeyEvent (события доверенные, как у человека),
        // с человеческой задержкой между буквами. Читаем поле только чтобы проверить результат.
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

                // Поля касаемся только тогда, когда по нему действительно можно бить: у
                // el.ClickAsync сначала идёт прокрутка элемента в область видимости, и если
                // Роблокс закрыл форму своим оверлеем (прокрутка страницы при этом lock'нута),
                // клик висит 180 с молча — ровно то «заедание», на которое жалуются. Поэтому
                // сначала снимок страницы, потом настоящий клик мышью по центру поля.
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

        // Тройной клик выделил содержимое поля — снимаем его доверенной клавишей
        // (нативный сеттер value выдал бы событию isTrusted=false).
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
        // Поверхности, которыми Роблокс прикрывает вход: PerimeterX/HUMAN (FunCaptcha),
        // reCaptcha Enterprise, Cloudflare Turnstile и собственная proof-of-work задача
        // Роблокса ("We detected unusual activity"). Список актуален по живым логам: чужой
        // движок обычно не трогает, а свой PoW Роблокс щёлкает сам в своей модалке.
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
                    // Поверхности, которыми Роблокс прикрывает вход в 2026-м. RAM раньше
                    // знал ровно одну (PerimeterX/HUMAN): не попало в список — детектор
                    // вернул null, приложение молча ждало куку до таймаута, и со стороны это
                    // выглядело как «капча появилась и не решается».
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

            // Собственная задача Роблокса поверх формы. Её не видит ни первая проверка (она
            // смотрит на URL кадров — у этого кадра URL «about:srcdoc»), ни вторая (она ищет
            // чужие виджеты и текст основного документа — подпись задачи живёт внутри самого
            // кадра). Замерено 03.12.2026: без этой проверки приложение стояло 180 с на клике
            // по полю под оверлеем и в журнале не было ни строки.
            JObject S = await ScreenStateAsync(page, UsernameField, PasswordField);

            if (S == null) return null;

            JArray B = S.Value<JArray>("blockers");

            if (B != null && B.HasValues)
            {
                JObject First = B.OfType<JObject>().First();

                return $"roblox-own-overlay: {First.Value<string>("sel")} {First["box"]?.ToString(Formatting.None)}, " +
                       $"кадр «{First.Value<string>("src")}», прокрутка_lock={S.Value<bool>("locked")}" +
                       (string.IsNullOrEmpty(NetworkChallengeSurface) ? "" : ", сеть звала {NetworkChallengeSurface}");
            }

            string InFrame = await ChallengeFrameAsync(page);
            if (InFrame != null) return InFrame + (string.IsNullOrEmpty(NetworkChallengeSurface) ? "" : ", сеть звала " + NetworkChallengeSurface);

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

        // Автоклик по чекбоксу челленджа. У всех трёх поверхностей это один клик мышью по
        // маленькому квадрату слева виджета (u-образный виджет ~300x60, чекбокс на x ~ 25 px),
        // а у своей proof-of-work модалки Роблокса — кнопка с подписью. Бьём сырым CDP
        // Input.dispatchMouseEvent: так событие доверенное и не зависит от того, какой из
        // десятка API PuppeteerSharp в этой версии доступен.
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

            // Своя модалка Роблокса (proof-of-work / «попросили подтвердить, что вы человек»):
            // ищем видимую кнопку с подходящей подписью и бьём по её центру.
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

                // Разбираем сами: PuppeteerSharp 20 раскладывает ответ через System.Text.Json,
                // а тот не умеет наполнять Newtonsoft JObject - падает на первом же булеане.
                JObject Spot = string.IsNullOrEmpty(Raw) || Raw == "null" ? null : JObject.Parse(Raw);

                if (Spot != null)
                {
                    Program.Logger.Info("[AccountBrowser] Пробую сам щёлкнуть по своей задаче Роблокса в основном документе");
                    TraceLogin("щёлкаю по задаче Роблокса (основной документ)");
                    await DispatchLoginClickAsync(page, Spot.Value<decimal>("x"), Spot.Value<decimal>("y"));
                }
            }
            catch { }

            // Кадр с задачей Роблокса (srcdoc или challenge-сервис): кнопка живёт ВНУТРИ кадра и
            // в основном документе её не видно. Кадр srcdoc — тот же источник, поэтому внутрь
            // можно заглянуть через contentDocument: берём координаты кнопки внутри кадра и
            // прибавляем сам кадр. Чужой кадр не открыть, но бить есть куда — в его центр.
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
                    Program.Logger.Info($"[AccountBrowser] Пробую сам щёлкнуть по задаче Роблокса: {Spot.Value<string>("how")}");
                    TraceLogin($"щёлкаю по задаче Роблокса: {Spot.Value<string>("how")}");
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

        // Чем Роблокс прикрывает вход — по URL фрейма или запроса.
        private static string SurfaceOfUrl(string Url)
        {
            if (Url == null) return null;

            if (Url.Contains("px-cdn.net") || Url.Contains("humanetatest") || Url.Contains("perimeterx") ||
                Url.Contains("funcaptcha") || Url.Contains("arkoselabs") || Url.Contains("services.fnspace"))
                return "perimeterx/funcaptcha";

            if (Url.Contains("recaptcha")) return "recaptcha";
            if (Url.Contains("challenges.cloudflare.com") || Url.Contains("turnstile")) return "turnstile";
            if (Url.Contains("pow-puzzle") || Url.Contains("/pow/") || Url.Contains("challenge.roblox.com")) return "roblox-challenge";

            // Собственная proof-of-work задача Роблокса ходит на apis.roblox.com/challenge, а не на
            // challenge.roblox.com. Раньше этот адрес был неизвестен, и приложение не замечало,
            // что страницу уже закрыли задачей.
            if (Url.Contains("apis.roblox.com/challenge") || Url.Contains("/challenge/v1/")) return "roblox-challenge-service";

            return null;
        }

        // Ждёт, пока челлендж на экране уйдёт (решат руками или снимется кликом). Виджет
        // трогается не чаще MaxWidgetClicks раз с паузой WidgetClickSpacingMs: дальше кликать
        // бессмысленно — только множить задачи.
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
                    Program.Logger.Warn("[AccountBrowser] антибот до отправки формы: «" + Challenge + "» - пробую кликнуть чекбокс; " +
                        "не выйдет - окно браузера на рабочем столе, жмите галку там. Жду до " + (timeoutMs / 1000) + " с.");
                    TraceLogin("антибот на странице: «" + Short(Challenge) + "», жду до " + (timeoutMs / 1000) + " с");
                }

                if (Challenge != Surface)
                {
                    Surface = Challenge;
                    Clicks = 0;

                    if (!AutoSolveCaptcha)
                    {
                        Program.Logger.Info("[AccountBrowser] на странице челлендж «" + Short(Challenge) +
                            "» — это капча для рук, RAM в неё не тычет (автоклик её ломает): решите в окне браузера");
                        TraceLogin("челлендж «" + Short(Challenge) + "»: не вмешиваюсь, жду рук");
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
                    Program.Logger.Warn($"[AccountBrowser] антибот не снят за {timeoutMs / 1000} с: «{Short(Challenge)}» - иду дальше как есть");
                    TraceLogin("антибот не снят за " + (timeoutMs / 1000) + " с");
                    MarkProfileChallenged(Challenge, "челлендж не снят ещё до отправки формы");
                    return;
                }

                await Task.Delay(1500);
                Waited += 1500;
            }
        }
        // После отправки формы: ждём сессионную куку. Антибот здесь не «продавливается»
        // кликами, поэтому бюджет такой: пару кликов по виджету (с паузами), затем
        // Перезагрузки страницы в этом цикле больше нет, и это главное изменение в поведении
        // вокруг капчи. Замер 04.12.2026 (harness/powflow_probe.exe, настоящий Chrome без
        // внешнего вмешательства): Роблоксов proof-of-work решает ЕГО СОБСТВЕННЫЙ скрипт на
        // странице, около секунды, после чего цепочка той же задачи идёт дальше
        // (proofofwork → captchav2 → chef → пусто). page.Reload обрывает эту работу и
        // запускает цепочку с нуля — именно это и выглядит как «бесконечная капча». Поэтому
        // теперь: виджет трогам (это то же, что делает человек), страницу не перезагружаем,
        // а пока челлендж висит, опрашиваем страницу РЕЖЕ — proof-of-work жмёт BigInteger
        // в основном потоке страницы, и каждый наш evaluate отнимает у него время.
        // Бюджет ожидания кончился — останавливаемся честно; профиль с незакрытым
        // челленджем попадает в журнал подожжённых.
        private async Task WaitForLoginCompletionAsync(Page page, string Username, string Password)
        {
            // Десять минут, а не четыре: капча captchav2 теперь решает РУКАМИ человек в окне,
            // RAM в неё не тычется и страницу не перезагружает — ему нужно просто дожить до
            // куки сессии, не мешая стороне.
            const int TimeoutMs = 600000;

            int Waited = 0, Retried = 0, Reloads = 0, Clicks = 0;
            bool Announced = false;
            string Surface = null;
            DateTime LastClick = DateTime.MinValue, LastQuiet = DateTime.MinValue, LastBanner = DateTime.MinValue;

            // Пауза между опросами страницы. Пока челленджа нет — 1.5 с, чтобы не пропустить
            // куку сессии. Пока висит — 10 с: допрашивать страницу каждые полторы секунды
            // означает вырывать у её же proof-of-work основной поток (замерено: его задача
            // считается ~1 с подряд, а не по кусочкам).
            int PauseMs = 1500;

            try
            {
                while (Waited < TimeoutMs)
                {
                    await Task.Delay(PauseMs);
                    Waited += PauseMs;

                    // Не «любая .ROBLOSECURITY», а та, которой не было до входа: старое значение
                    // этого профиля не должно выдаваться за свежий вход.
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
                            Program.Logger.Warn("[AccountBrowser] на странице логина челлендж «" + Challenge + "» - " +
                                "клик по чекбоксу пробую сам, не возьмёт - жму руками в окне браузера; FunCaptcha решается только с ключом NopechaKey.");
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

                        // Страницу НЕ перезагружаем: см. комментарий к методу. Раз в минуту
                        // честно говорим, что ждём и почему не мешаем.
                        if ((DateTime.UtcNow - LastQuiet).TotalMilliseconds >= 60000)
                        {
                            LastQuiet = DateTime.UtcNow;
                            Program.Logger.Info($"[AccountBrowser] челлендж «{Challenge}» висит {Waited / 1000} с — страницу не трогаю, " +
                                $"опрос режу до {PauseMs / 1000} с: proof-of-work считает собственный скрипт Роблокса");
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

            if (Still != null) MarkProfileChallenged(Still, "челлендж висит до самого таймаута входа");

            Program.Logger.Error("Timed out waiting for login completion / captcha resolution " +
                $"(профиль «{(ActiveProfile != null ? Path.GetFileName(ActiveProfile) : "?")}», перезагрузок {Reloads}, кликов по виджету {Clicks}).");
        }

        // Перезагрузка страницы логина с повторным вводом и отправкой. Пауза после навигации
        // нужна, чтобы React успел отрисовать форму: без неё печать уходит в несуществующие
        // поля.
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

        // Роблокс поднимает свою proof-of-work задачу запросами к apis.roblox.com/challenge
        // (в 2026-м — /challenge/v1/continue). По одному такому запросу видно, что страницу
        // закрыли задачей, ещё до того как догадаешься разглядывать кадры: раньше приложение
        // молча ждало куку, а в журнале не было ни строки про то, что произошло.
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

                // Сам по себе этот запрос ещё ничего не значит: Роблокс зовёт свой
                // challenge-сервис и когда задача решается молча, без окна. Важно обратное —
                // если после него форма оказалась закрыта, мы теперь это видим.
                Program.Logger.Info($"[AccountBrowser] Роблокс зовёт свой антибот-сервис «{Surface}» ({Url.Split('?')[0]}) — " +
                    "само по себе это нормально, задача может решиться и без окна");
                TraceLogin($"роблоксовский антибот-запрос: {Surface}");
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

                // Ответ страницы входа пишется всегда, а не только когда он 200: 403 с
                // «Неверное имя пользователя или пароль» и 403 от антибота выглядят одинаково
                // для пользователя («окно стоит, ничего не происходит»), и без этой записи их
                // нечем различить.
                // Только те запросы, которыми кончается сам вход. Страница логина при загрузке
                // сама дёргает v1/passkey/StartAuthentication — это не попытка войти, и писать
                // про неё «ответ на вход» значит врать в журнале.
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

            Program.Logger.Info($"[AccountBrowser] Добавляю аккаунт по входу ({Why ?? "источник не указан"})");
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

            // Явное переопределение из BrowserConfig.json важнее всего.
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

            // Реестр — самый честный источник: там лежит путь, который сам установщик Chrome
            // записал (включая случай, когда Chrome стоит на диске D:).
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

            // ProgramFiles из 32-битного процесса = "C:\Program Files (x86)", а Chrome лежит в
            // обычном "Program Files" — поэтому переменные окружения и прямые пути обязательны.
            // Именно из-за этого 19.11 18:09:16 RAM честно отрапортовал "стартую Chrome for
            // Testing 138" вместо установленного Chrome: путь не нашёлся.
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

        // ---- журнал «подожжённых» профилей (облегчённый аналог PairTrust из Keeper) ----
        // Роблокс запоминает заблокированный профиль: куки PerimeterX и локальное состояние
        // живут внутри chrome-profile-N. Без учёта этого добавление каждого нового аккаунта
        // начиналось с chrome-profile-0 — то есть с уже палёного слота, — и пользователь
        // получал ту же капчу по кругу.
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

            // Пара IP+профиль — именно то, что помнит Роблокс; заводим счётчик и на неё,
            // чтобы по журналу было видно, крутится ли один и тот же IP.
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

            Program.Logger.Warn($"[AccountBrowser] профиль «{Key}» словил челлендж «{Surface}» ({Why}) - случай {Count}{(string.IsNullOrEmpty(ActiveProxyHost) ? "" : ", прокси " + ActiveProxyHost)}; " +
                (Count >= BurnedProfileLimit
                    ? "считаю слот подожжённым, следующий аккаунт пойдёт на другой"
                    : "учитываю это при выборе слота"));
        }

        // Формат строки в proxies.txt: [протокол://]ip:port@user:pass — то есть креды идут
        // ПОСЛЕ '@', поэтому в лог берём только левую часть.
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

        // Порядок слотов: родной слот аккаунта (на нём уже есть репутация пары IP+профиль),
        // затем свободные по возрастанию числа челленджей, и лишь в самом конце — всё остальное,
        // чтобы у запуска был шанс вместо мгновенного отказа.
        //
        // Для входа «Добавить аккаунт» (Index < 0) родного слота нет. Раньше он считался как
        // chrome-profile-0, и каждый новый вход начинался с одного и того же слота — пока тот
        // не наберёт 5 челленджей. То есть Роблокс попадал на уже подожжённый профиль, а
        // чистые слоты не использовались. Теперь незнакомый вход идёт по возрастанию числа
        // челленджей.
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
                    // Строкой, не JObject: см. комментарий у виджета челленджа.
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
                Program.Logger.Warn("[AccountBrowser] кнопку отправки формы логина не нашёл - видимые кнопки страницы: «" +
                    (Spot?.Value<string>("buttons") ?? "<пусто>") + "» - жду, пока нажмут руками");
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

        // Инвентарь страницы логина: поля, кнопки, заголовок, адрес. Строкой и в отдельную
        // константу по той же причине, что и пикер кнопки: ответ из страницы всегда читаем сами.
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
        /// Что на странице логина на самом деле: поля, кнопки, заголовок, адрес. Разметка
        /// страницы у Роблокса меняется чаще, чем наши селекторы, и гадать по логу «поле не
        /// приняло фокус» бессмысленно - нужен настоящий список атрибутов. Печатается один раз
        /// за попытку входа, чтобы не заливать лог.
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