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
        private const int WidgetClickSpacingMs = 20000;
        private const int MaxLoginReloads = 2;
        private const int ReloadSpacingMs = 40000;
        private const int BurnedProfileLimit = 5;

        private const string UsernameField = "#login-username, input[name='username'], input[type='text'][id*='username' i]";
        private const string PasswordField = "#login-password, input[name='password'], input[type='password']";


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
                // Keep all of PuppeteerSharp's default launch arguments EXCEPT --enable-automation:
                // that flag is what makes Chrome show the "Chrome for Testing is for automated testing
                // purposes only" / "Chrome is being controlled by automated test software" infobars.
                // Puppeteer's default argument set is itself a well-known bot fingerprint, so dropping
                // it wholesale is on purpose - a plain double-clicked Chrome has none of them.
                IgnoreDefaultArgs = true,
                IgnoredDefaultArgs = new[] { "--enable-automation" }
            };

            // Отпечаток снимаем настоящий, а не «стелс». Замерен на этой машине (harness/fp_probe.exe):
            // чистый запуск установленного Chrome 157.0.8103.79 даёт navigator.webdriver=false с
            // нативным геттером, 5 настоящих плагинов, languages ru-RU/ru/en-US/en, GPU-рендерер
            // ANGLE (NVIDIA RTX 2060 SUPER), UA-CH 157.0.8103.79 согласно UA. StealthPlugin же со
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
                    await Fetcher.DownloadAsync(PuppeteerSharp.BrowserData.Chrome.DefaultBuildId);
                    EngineFullVersion = PuppeteerSharp.BrowserData.Chrome.DefaultBuildId;
                    Program.Logger.Warn($"[AccountBrowser] стартую Chrome for Testing {EngineFullVersion} (запасной движок)");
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
                };
            else if (Proxy != null) browser.Disconnected += (s, e) => Proxy.Dispose();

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
            // Основной путь — браузер, настоящий окно и настоящий клик. HTTP-вход (порт способа из
            // RobloxKeeper) оставлен опцией в RAMSettings.ini: HttpLogin=true. Он отвечает на тот же
            // POST /v2/login без страницы «Verify you are human», но ни одного входа ним ещё не
            // проверялось на живом аккаунте, поэтому по умолчанию он выключен.
            if (!string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password) &&
                AccountManager.General.Exists("HttpLogin") && AccountManager.General.Get<bool>("HttpLogin") &&
                await LoginOverHttp(Username, Password)) return;

            await LaunchBrowser("https://roblox.com/login", Arguments: Arguments, PostNavigation: async (page) => await LoginTask(page, Username, Password));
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
                Program.Logger.Error($"[вход] {Username}: Роблокс отказал в самих данных - HTTP " +
                    $"{R.Status}{(R.ErrorCode >= 0 ? " code=" + R.ErrorCode : "")} " +
                    $"{(string.IsNullOrEmpty(R.ErrorMessage) ? "без сообщения" : "«" + R.ErrorMessage + "»")}; " +
                    "браузер тут не поможет");
                return true;
            }

            Program.Logger.Warn($"[вход] {Username}: чистым HTTP не вышло ({R}) — пробую браузером");
            return false;
        }

        public async Task LoginTask(Page page, string Username = "", string Password = "")
        {
            page.RequestFinished += Page_RequestFinished;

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
                }
            }
            catch (Exception ex) { Program.Logger.Warn($"[AccountBrowser] Could not clear stale session cookies: {ex.Message}"); }

            // If an anti-bot challenge is already on screen (very risky IP), the modal blocks the
            // form - wait for it to be solved before filling anything.
            await WaitForChallengeAsync(page, 120000);

            await page.EvaluateExpressionAsync(@"document.body.classList.remove(""light-theme"");document.body.classList.add(""dark-theme"");");

            try
            {
                bool FilledUser = string.IsNullOrEmpty(Username) || (await FillFieldAsync(page, UsernameField, Username)) == Username;
                bool FilledPass = string.IsNullOrEmpty(Password) || (await FillFieldAsync(page, "#login-password, input[name='password'], input[type='password']", Password)) == Password;

                if (FilledUser && FilledPass && !string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Password))
                {
                    await Task.Delay(300);

                    // Final pre-submit check: React re-renders are not on a fixed schedule, so even
                    // a field that was stable a moment ago can get wiped right before the click.
                    // Re-verify both fields and re-fill anything that got wiped (by now React is
                    // fully hydrated, so the refill will stick).
                    if (await ReadFieldAsync(page, UsernameField) != Username)
                        await FillFieldAsync(page, UsernameField, Username);
                    if (await ReadFieldAsync(page, "#login-password, input[name='password'], input[type='password']") != Password)
                        await FillFieldAsync(page, "#login-password, input[name='password'], input[type='password']", Password);
                    await Task.Delay(300);

                    if (await ReadFieldAsync(page, UsernameField) == Username && await ReadFieldAsync(page, "#login-password, input[name='password'], input[type='password']") == Password)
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
                else Program.Logger.Error($"Login fields could not be filled reliably (user: {FilledUser}, pass: {FilledPass}) - login not submitted");
            }
            catch (Exception ex) { Program.Logger.Error($"An exception was caught while trying to automatically log in: {ex}"); }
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

                try { await page.WaitForFunctionAsync("() => document.readyState === 'complete'", new WaitForFunctionOptions { Timeout = 15000 }); }
                catch { }

                try
                {
                    await el.ClickAsync(new PuppeteerSharp.Input.ClickOptions { Count = 3, Delay = Rng.Next(40, 110) });
                    await Task.Delay(Rng.Next(90, 220));

                    if (!await IsFocusedAsync(el)) { await el.FocusAsync(); await Task.Delay(120); }
                    if (!await IsFocusedAsync(el))
                    {
                        Program.Logger.Warn($"[AccountBrowser] поле {selector} не приняло фокус (попытка {attempt + 1}) - повторяю");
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
            catch { return null; }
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
                    await DispatchLoginClickAsync(page, Spot.Value<decimal>("x"), Spot.Value<decimal>("y"));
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
                }

                if (Challenge != Surface)
                {
                    Surface = Challenge;
                    Clicks = 0;
                }

                if (Clicks < MaxWidgetClicks && (DateTime.UtcNow - LastClick).TotalMilliseconds >= WidgetClickSpacingMs)
                {
                    Clicks++;
                    LastClick = DateTime.UtcNow;
                    Program.Logger.Info($"[AccountBrowser] клик по виджету челленджа, попытка {Clicks}/{MaxWidgetClicks}");
                    await TryAutoSolveLoginChallengeAsync(page);
                }

                if (Waited >= timeoutMs)
                {
                    MarkProfileChallenged(Challenge, "челлендж не снят ещё до отправки формы");
                    return;
                }

                await Task.Delay(1500);
                Waited += 1500;
            }
        }
        // После отправки формы: ждём сессионную куку. Антибот здесь не «продавливается»
        // кликами, поэтому бюджет такой: пару кликов по виджету (с паузами), затем
        // MaxLoginReloads перезагрузок страницы логина с паузой ReloadSpacingMs (после
        // челленджа форма остаётся висеть, и только свежая навигация даёт чистую сессию
        // Роблокса). Бюджет кончился — останавливаемся честно, а не крутим капчу до
        // бесконечности; профиль с незакрытым челлендпом попадает в журнал подожжённых.
        private async Task WaitForLoginCompletionAsync(Page page, string Username, string Password)
        {
            const int TimeoutMs = 240000;

            int Waited = 0, Retried = 0, Reloads = 0, Clicks = 0;
            bool Announced = false;
            string Surface = null;
            DateTime LastClick = DateTime.MinValue, LastReload = DateTime.MinValue, LastBanner = DateTime.MinValue;

            try
            {
                while (Waited < TimeoutMs)
                {
                    await Task.Delay(1500);
                    Waited += 1500;

                    if ((await page.GetCookiesAsync("https://roblox.com/")).Any(c => c.Name == ".ROBLOSECURITY"))
                    {
                        Program.Logger.Info($"Login completed in {Waited / 1000}s, session cookie received.");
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
                        }

                        if (Challenge != Surface)
                        {
                            Surface = Challenge;
                            Clicks = 0;
                        }

                        if (Clicks < MaxWidgetClicks && (DateTime.UtcNow - LastClick).TotalMilliseconds >= WidgetClickSpacingMs)
                        {
                            Clicks++;
                            LastClick = DateTime.UtcNow;
                            Program.Logger.Info($"[AccountBrowser] клик по виджету челленджа, попытка {Clicks}/{MaxWidgetClicks}");
                            await TryAutoSolveLoginChallengeAsync(page);
                            continue;
                        }

                        if (Reloads < MaxLoginReloads && (DateTime.UtcNow - LastReload).TotalMilliseconds >= ReloadSpacingMs)
                        {
                            Reloads++;
                            LastReload = DateTime.UtcNow;
                            Program.Logger.Warn($"[AccountBrowser] челлендж «{Challenge}» кликом не снимается - перезагружаю страницу логина " +
                                $"(перезагрузка {Reloads}/{MaxLoginReloads}, дальше нужен свежий профиль или решатель)");
                            await ReloadAndResubmitAsync(page, Username, Password);
                        }

                        continue;
                    }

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

        private async void Page_RequestFinished(object sender, RequestEventArgs e)
        {
            try
            {
                Uri Url = new Uri(e.Request.Url);

                // For redirected/aborted requests e.Request.Response can be null (or its body
                // is unavailable); the old unguarded access crashed the UI thread here during
                // the roblox.com login redirect chain.
                var Response = e.Request.Response;

                if (Response != null && Response.Status == HttpStatusCode.OK && e.Request.Method == HttpMethod.Post && Url.Host == "auth.roblox.com")
                {
                    if ((Url.AbsolutePath == "/v2/login" || Url.AbsolutePath == "/v2/signup") && e.Request.PostData != null && Utilities.TryParseJson((string)e.Request.PostData, out JObject LoginData))
                    {
                        if (LoginData?["password"]?.Value<string>() is string password && !string.IsNullOrEmpty(password) && LoginData?["ctype"].Value<string>() is string loginType && loginType.ToLowerInvariant() == "username")
                            Password = password;

                        if ((await page.GetCookiesAsync("https://roblox.com/")).FirstOrDefault(Cookie => Cookie.Name == ".ROBLOSECURITY") is CookieParam Cookie)
                            await AddAccount(Cookie);
                    }
                    else if (Regex.IsMatch(Url.AbsolutePath, "/users/[0-9]+/two-step-verification/login") && (await page.GetCookiesAsync("https://roblox.com/")).FirstOrDefault(Cookie => Cookie.Name == ".ROBLOSECURITY") is CookieParam Cookie)
                        await AddAccount(Cookie);
                }
            }
            catch (Exception x) { Program.Logger.Error($"Page_RequestFinished error: {x.Message}"); }
        }

        private async Task AddAccount(CookieParam SecurityToken)
        {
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

            if (AllBurned || Burns(Home) < BurnedProfileLimit) Order.Add(Home);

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