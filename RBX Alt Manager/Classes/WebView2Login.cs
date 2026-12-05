using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RBX_Alt_Manager
{
    /// <summary>Итог входа во встроенном браузере.</summary>
    public sealed class WebView2LoginResult
    {
        public bool Success;
        public string Cookie;
        public string FailReason;

        public static WebView2LoginResult Ok(string Cookie) =>
            new WebView2LoginResult { Success = true, Cookie = Cookie };

        public static WebView2LoginResult Fail(string Reason) =>
            new WebView2LoginResult { Success = false, FailReason = Reason };
    }

    /// <summary>
    /// Вход во встроенном браузере WebView2 (Edge-рантайм) БЕЗ отладочного протокола (CDP).
    ///
    /// Почему именно так — разбор в ../harness/NOTES-captcha.md и в разборе RobloxKeeper
    /// (ANTIBOT-2026-10-27.md): первый слой, который видит нас, — Cloudflare/PerimeterX, и он
    /// смотрит на TLS-подпись и репутацию клиента; WebView2 = Edge-рантайм, то есть та же
    /// подпись, что у обычного браузера человека. Челленджи (proof-of-work, turnstile, код из
    /// письма) страница закрывает СВОИМ скриптом и руками человека; мы в них не вмешиваемся.
    ///
    /// Что сломалось 05.12.2026 (диагностика harness/wv2diag): на текущем варианте страницы
    /// входа #login-button НЕТ, а первый button[type=submit] — декоративная кнопка сверху
    /// (33×28, без текста, без владельца-формы): клик по ней запускает passkey-церемонию
    /// (auth.roblox.com/v1/passkey/StartAuthentication) и страница молча виснет. Настоящая
    /// кнопка — type=submit ВНУТРИ формы с #login-password, с текстом «Sign in», disabled=true
    /// пока поля не приняты. Поэтому кнопка ищется как submit-контрол формы пароля, а не как
    /// первый submit на странице; после заполнения проверяется, что кнопка разблокировалась.
    ///
    /// Кука сессии достаётся через CookieManager встроенного браузера — отладочный протокол
    /// для этого не нужен вообще.
    /// </summary>
    public static class WebView2Login
    {
        public static async Task<WebView2LoginResult> RunAsync(string User, string Pass, string ProfileDir,
            Action<string> Log = null, int TimeoutMs = 600000)
        {
            using (var Window = new LoginWindow(User, Pass, ProfileDir, Log, TimeoutMs))
            {
                Window.ShowDialog();
                return Window.Result ?? WebView2LoginResult.Fail("Окно закрыто без результата.");
            }
        }

        private sealed class LoginWindow : Form
        {
            private readonly string _User, _Pass, _ProfileDir;
            private readonly Action<string> _Log;
            private readonly int _TimeoutMs;
            private readonly WebView2 _Web = new WebView2();
            private readonly Label _Status = new Label();
            private readonly Button _Ready = new Button();
            private readonly Button _Cancel = new Button();
            internal WebView2LoginResult Result;
            private bool _CookieNamesLogged;
            private bool _ChallengeSaid;
            private volatile bool _PollNow;
            private DateTime _Start;

            public LoginWindow(string User, string Pass, string ProfileDir, Action<string> Log, int TimeoutMs)
            {
                _User = User ?? "";
                _Pass = Pass ?? "";
                _ProfileDir = ProfileDir;
                _Log = Log;
                _TimeoutMs = TimeoutMs;

                Text = "Вход через встроенный браузер (WebView2, без отладочного протокола)";
                StartPosition = FormStartPosition.CenterParent;
                MinimumSize = new Size(720, 480);
                Size = new Size(1020, 720);

                _Web.Dock = DockStyle.Fill;

                _Status.Dock = DockStyle.Top;
                _Status.Height = 46;
                _Status.Padding = new Padding(8, 6, 8, 0);
                _Status.Text = "Открываю страницу входа…";

                var Bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(6) };
                _Ready.Text = "Готово (проверить куку)";
                _Ready.Width = 200;
                _Ready.Click += (S, E) => { _PollNow = true; };
                _Cancel.Text = "Отмена";
                _Cancel.Width = 120;
                _Cancel.Click += (S, E) =>
                {
                    Result = WebView2LoginResult.Fail("Отменено пользователем.");
                    Close();
                };
                Bar.Controls.Add(_Ready);
                Bar.Controls.Add(_Cancel);

                Controls.Add(_Web);
                Controls.Add(_Status);
                Controls.Add(Bar);

                // Окно закрыли без входа — всё равно вычищаем куки профиля, чтобы сессия
                // (хотя бы черновая) не оставалась в wv2-profile.
                FormClosed += (S, E) =>
                {
                    try
                    {
                        if (_Web.CoreWebView2 != null)
                        {
                            _Web.CoreWebView2.CookieManager.DeleteAllCookies();
                            _Log("Окно закрыто — куки профиля вычищены.");
                        }
                    }
                    catch
                    {
                        // Окно уже разрушается — чистка не критична.
                    }
                };
                Shown += (S, E) => _ = RunAsync();
            }

            private void Say(string Text)
            {
                _Status.Text = Text;
                _Log?.Invoke(Text);
            }

            private async Task ClearCookiesAsync(CoreWebView2 Core)
            {
                try
                {
                    Core.CookieManager.DeleteAllCookies();
                    IReadOnlyList<CoreWebView2Cookie> Left =
                        await Core.CookieManager.GetCookiesAsync("https://www.roblox.com/");
                    Say("Куки профиля очищены после захвата (на roblox.com осталось: " + Left.Count + ").");
                }
                catch (Exception E)
                {
                    Say("Очистку кук профиля не удалось выполнить: " + E.Message);
                }
            }

            private async Task<string> SecurityCookieAsync(CoreWebView2 Core)
            {
                try
                {
                    IReadOnlyList<CoreWebView2Cookie> Cookies =
                        await Core.CookieManager.GetCookiesAsync("https://www.roblox.com/");
                    CoreWebView2Cookie Found = Cookies.FirstOrDefault(C => C.Name == ".ROBLOSECURITY");
                    if (Found == null && !_CookieNamesLogged)
                    {
                        _CookieNamesLogged = true;
                        Say("Куки roblox.com visibles: " +
                            string.Join(", ", System.Linq.Enumerable.Select(Cookies, C => C.Name)) +
                            " — сессионной (.ROBLOSECURITY) среди них нет.");
                    }
                    return Found?.Value;
                }
                catch
                {
                    return null;
                }
            }

            private static readonly Random _Rand = new Random();
            private static int Rand(int Lo, int Hi) => _Rand.Next(Lo, Hi + 1);
            private string _SubmitWay = "?";

            private async Task WaitForFieldsAsync(CoreWebView2 Core, params string[] Selectors)
            {
                for (int I = 0; I < 40; I++)
                {
                    bool All = true;
                    foreach (string Sel in Selectors)
                    {
                        try
                        {
                            string R = await Core.ExecuteScriptAsync(
                                "(function(){return document.querySelector('" + Sel + "')?'1':'0';})()");
                            if (!R.Contains("1")) { All = false; break; }
                        }
                        catch { All = false; break; }
                    }
                    if (All) return;
                    await Task.Delay(500);
                }
                Say("Поля формы не появились за 20 с — пробую как есть.");
            }

            // Заполнение ТОЛЬКО средствами страницы: нативный сеттер значения +
            // input/change события (React controlled inputs так обновляются). SendKeys и
            // Focus убраны полностью — раньше нажатия уходили в окно, которое держало фокус ОС.
            private static string FillJs(string Selector, string Value)
            {
                string Esc = Value.Replace(@"\", @"\\").Replace("'", @"\'").Replace("\r", "");
                return "(function(){var e=document.querySelector('" + Selector + "');" +
                    "if(!e)return '0';" +
                    "var d=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value');" +
                    "if(d&&d.set)d.set.call(e,'" + Esc + "');else e.value='" + Esc + "';" +
                    "e.dispatchEvent(new Event('input',{bubbles:true}));" +
                    "e.dispatchEvent(new Event('change',{bubbles:true}));" +
                    "return e.value?'1':'0';})()";
            }

            private static string ClearJs(string Selector)
            {
                return "(function(){var e=document.querySelector('" + Selector + "');" +
                    "if(!e)return '0';" +
                    "var d=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value');" +
                    "if(d&&d.set)d.set.call(e,'');else e.value='';" +
                    "e.dispatchEvent(new Event('input',{bubbles:true}));" +
                    "return 'cleared';})()";
            }

            private async Task TypeIntoAsync(CoreWebView2 Core, string Selector, string Value)
            {
                if (string.IsNullOrEmpty(Value)) return;

                for (int Attempt = 0; Attempt < 4; Attempt++)
                {
                    try
                    {
                        string R = await Core.ExecuteScriptAsync(FillJs(Selector, Value));
                        if (R != null && R.Contains("1"))
                        {
                            await Task.Delay(Rand(150, 350));
                            if (await FieldFilledAsync(Core, Selector)) return;
                        }
                    }
                    catch { }

                    Say("Поле " + Selector + " не приняло ввод, попытка " + (Attempt + 1) + "/4.");
                    await Task.Delay(Rand(300, 600));
                }
            }

            private async Task<bool> FieldFilledAsync(CoreWebView2 Core, string Selector)
            {
                try
                {
                    string R = await Core.ExecuteScriptAsync(
                        "(function(){var e=document.querySelector('" + Selector + "');" +
                        "return e && e.value ? '1' : '0';})()");
                    return R.Contains("1");
                }
                catch { return false; }
            }

            // ---- Поиск и нажатие НАСТОЯЩЕЙ кнопки входа -------------------------------
            //
            // На текущем варианте страницы #login-button нет, а первый button[type=submit]
            // — декоративная кнопка сверху (без текста, без формы): её клик запускает
            // passkey-церемонию и страница виснет (diag2 от 05.12.2026 07:46).
            // ПРАВИЛО (после факта 05.12.2026 вечером: без формы поиска в шаблоне код
            // схватил «Log In» из шапки/main menu и уткнулся туда — страница ушла в меню).
            // Нажимать можно ТОЛЬКО кнопку внутри формы логина. Порядок такой:
            // 1) #login-button (старый вариант страницы), если видим и вне шапки;
            // 2) submit-контрол с текстом Sign In / Log In / Войти ВНУТРИ формы #login-password;
            // 3) безымянный submit ВНУТРИ той же формы (это кнопка страницы, не шапки);
            // 4) ничего вне формы НЕ берём: 'noform' — формы входа нет (чужая страница/
            //    редирект/не догрузилось), 'noformbtn' — форма есть, кнопки нет.
            //вне формы — 'noform'.
            // Кнопки из header/nav/#header отбрасываем всегда. Найденную кнопку запоминаем
            // в window.__ramLoginBtn, чтобы клик и повторный поиск были по одному элементу.
            private const string FindButtonJs =
                "(function(){" +
                "function vis(b){try{var r=b.getBoundingClientRect();return r.width>=80&&r.height>=20;}catch(e){return false;}}" +
                "function isTxt(el){var t=((el.textContent||'')+' '+(el.value||'')).trim();return /sign in|log in|войти|логин/i.test(t);}" +
                "function inChrome(el){try{return !!el.closest('header,nav,[role=navigation],#header,.rbx-header,#navigation-header');}catch(e){return false;}}" +
                "function usable(b){return b&&vis(b)&&!inChrome(b);}" +
                "var b=document.getElementById('login-button');" +
                "if(!(b&&usable(b)&&isTxt(b))){" +
                "  b=null;" +
                "  var p=document.querySelector('#login-password'), f=p&&p.form, cands=[];" +
                "  if(f)cands=f.querySelectorAll('button[type=submit],input[type=submit],button');" +
                "  for(var i=0;i<cands.length;i++){if(usable(cands[i])&&isTxt(cands[i])){b=cands[i];break;}}" +
                "  if(!b&&f){cands=f.querySelectorAll('button[type=submit],input[type=submit]');" +
                "    for(i=0;i<cands.length;i++){if(usable(cands[i])){b=cands[i];break;}}}" +
                "  if(!b)return p?'noformbtn':'noform';}" +
                "if(!b.form&&b.id!=='login-button')return 'noform';" +
                "try{b.scrollIntoView({block:'center'});}catch(e){}" +
                "window.__ramLoginBtn=b;" +
                "var r=b.getBoundingClientRect();" +
                "return JSON.stringify({found:1,dis:!!b.disabled,txt:((b.textContent||b.value)||'').trim().slice(0,30)," +
                "act:b.form?(b.form.getAttribute('action')||'').slice(0,40):''," +
                "rect:[Math.round(r.left),Math.round(r.top),Math.round(r.width),Math.round(r.height)]});" +
                "})()";

            // Клик ставим только пока страница та же (/login) и кнопка всё ещё в форме:
            // после редиректа в меню окно не должно никуда тыкать ещё раз.
            private const string ClickButtonJs =
                "(function(){var b=window.__ramLoginBtn;" +
                "if(!b||!b.isConnected)return 'stale';" +
                "if(location.href.indexOf('/login')<0)return 'offpage';" +
                "if(!b.form&&b.id!=='login-button')return 'noform';" +
                "if(b.disabled)return 'disabled';" +
                "b.click();return 'clicked';})()";

            private const string ButtonStateJs =
                "(function(){var b=window.__ramLoginBtn;if(!b)return 'nobtn';return b.disabled?'disabled':'enabled';})()";

            private const string RequestSubmitJs =
                "(function(){var p=document.querySelector('#login-password');var f=p&&p.form;" +
                "if(!f){var fs=document.querySelectorAll('form');" +
                "for(var i=0;i<fs.length;i++){if(fs[i].querySelector('#login-password,#login-username')){f=fs[i];break;}}}" +
                "if(!f)return 'noform';" +
                "if(f.requestSubmit){f.requestSubmit();return 'requestSubmit';}" +
                "var b=f.querySelector('button[type=submit]');if(b){b.click();return 'btn-in-form';}" +
                "f.submit();return 'submit';})()";

            private async Task<string> ButtonInfoAsync(CoreWebView2 Core)
            {
                try
                {
                    string R = await Core.ExecuteScriptAsync(FindButtonJs);
                    return R ?? "null";
                }
                catch (Exception E) { return "ERR " + E.Message; }
            }

            // Кнопка разблокируется только когда страница приняла ввод. Если она всё ещё
            // disabled — значения не дошли до состояния страницы: чистим поля и заполняем
            // заново (до 3 раундов).
            private async Task EnsureFieldsAcceptedAsync(CoreWebView2 Core)
            {
                for (int Round = 0; Round < 4; Round++)
                {
                    string State = await Core.ExecuteScriptAsync(ButtonStateJs) ?? "";
                    if (State.Contains("enabled")) return;
                    if (State.Contains("nobtn")) return; // кнопки нет — проверять нечего

                    Say("Кнопка входа ещё заблокирована — поле не принято страницей, переполняю (round " +
                        (Round + 1) + "/3).");
                    await Core.ExecuteScriptAsync(ClearJs("#login-username"));
                    await Core.ExecuteScriptAsync(ClearJs("#login-password"));
                    await Task.Delay(Rand(200, 400));
                    if (!string.IsNullOrEmpty(_User)) await TypeIntoAsync(Core, "#login-username", _User);
                    if (!string.IsNullOrEmpty(_Pass)) await TypeIntoAsync(Core, "#login-password", _Pass);
                    await Task.Delay(Rand(400, 700));
                }
            }

            // «Отправку приняли» = кука появилась, ИЛИ страница ответила отказом (значит,
            // POST ушёл), ИЛИ форма исчезла (ушла на другую ступень/2FA/челлендж).
            // Пока форма на месте и тишина — клик НЕ сработал, нужен запасной путь.
            // (Старая версия считала «принято» сам факт наличия формы — запасные пути не
            // запускались никогда, и клики по декоративной кнопке оставались незамеченными.)
            private const string SubmitStateJs =
                "(function(){" +
                "var u=document.querySelector('#login-username');" +
                "var p=document.querySelector('#login-password');" +
                "var t=(document.body?document.body.innerText:'').toLowerCase();" +
                "if(t.indexOf('incorrect')>=0||t.indexOf('try again')>=0||t.indexOf('wrong password')>=0)return 'reject';" +
                "if(!u||!p)return 'formgone';" +
                "return 'idle';})()";

            // Ждём «отклик страницы» до GraceSec секунд: кука, отказ или исчезновение формы.
            // ВАЖНО: каждый повторный submit — это ещё один POST /v2/login, а Роблокс считает
            // попытки и при их накоплении режет вход (05.12.2026: после серии проб —
            // «An unknown error occurred»). Поэтому запасных путей ровно два (клик +
            // requestSubmit) и между ними выдержка, а не повторами подряд.
            private async Task<bool> SubmitTakenAsync(CoreWebView2 Core, int GraceSec)
            {
                DateTime End = DateTime.UtcNow.AddSeconds(GraceSec);
                while (DateTime.UtcNow < End)
                {
                    await Task.Delay(1500);
                    try
                    {
                        string Cookie = await SecurityCookieAsync(Core);
                        if (!string.IsNullOrEmpty(Cookie)) return true;
                        string R = await Core.ExecuteScriptAsync(SubmitStateJs) ?? "";
                        if (R.Contains("reject") || R.Contains("formgone")) return true;
                    }
                    catch { return true; } // ошибка скрипта — обычно страница уже ушла
                }
                return false;
            }

            private async Task SubmitAsync(CoreWebView2 Core)
            {
                string Info = await ButtonInfoAsync(Core);
                string Norm = Info.Replace("\\", "").Replace("\"", "");
                _Log?.Invoke("кнопка входа: " + Norm);

                // Формы входа на странице нет (редирект в меню, другой вариант страницы,
                // страница не догрузилась). Кнопку вне формы не хватаем и не жмём:
                // переспрашиваем страницу несколько раз, потом только наблюдаем.
                for (int Try = 0; Try < 3 && (Norm.Contains("noform") || Norm.Contains("nobtn")); Try++)
                {
                    Say("Формы входа на странице не вижу — жду 3 с и ищу заново (" +
                        (Try + 1) + "/3), ничего не нажимаю.");
                    await Task.Delay(3000);
                    Info = await ButtonInfoAsync(Core);
                    Norm = Info.Replace("\\", "").Replace("\"", "");
                    _Log?.Invoke("кнопка входа (попытка " + (Try + 1) + "): " + Norm);
                }

                if (Norm.Contains("noform") || Norm.Contains("nobtn"))
                {
                    _SubmitWay = "кнопку входа не нашёл (страница: " + Norm + ") — не нажимал";
                    return; // дальше только наблюдение: кука ловится опросом, довести может человек
                }

                // Если страница ещё не приняла ввод — кнопка disabled; переполняем.
                if (Norm.Contains("dis:true"))
                    await EnsureFieldsAcceptedAsync(Core);

                // 1) DOM-клик по найденной настоящей кнопке (путь, доказавший рабочий
                //    прогоном real3: кука через 7 с).
                string Click = "";
                try { Click = (await Core.ExecuteScriptAsync(ClickButtonJs) ?? "").Replace("\"", ""); }
                catch (Exception E) { Click = "ERR " + E.Message; }
                _SubmitWay = "DOM-клик по кнопке Sign In (" + Click + ")";

                if (await SubmitTakenAsync(Core, 20)) return;

                // 2) Единственный запасной путь: requestSubmit формы пароля — запускает
                //    submit-обработчик страницы, даже если клик по кнопке не сработал.
                //    Больше ничего не переподжигаем: каждый лишний POST жжёт лимит входов.
                try
                {
                    string Rs = (await Core.ExecuteScriptAsync(RequestSubmitJs) ?? "").Replace("\"", "");
                    if (Rs != "noform")
                    {
                        _SubmitWay += " + requestSubmit формы (" + Rs + ")";
                        if (await SubmitTakenAsync(Core, 20)) return;
                    }
                }
                catch { }

                // Дальше только наблюдение в основном цикле: челлендж/2FA закрывает человек,
                // кука ловится опросом; отказ («unknown error» и пр.) распознаётся сразу.
            }

            // Челленджи не трогаем, но и не молчим: если на странице появился виджет
            // проверки — один раз говорим, что нужно пройти её руками в окне.
            private const string ChallengeJs =
                "(function(){var s=[];" +
                "var fr=document.querySelectorAll('iframe');" +
                "for(var i=0;i<fr.length;i++){var src=(fr[i].src||'').toLowerCase();" +
                "if(src.indexOf('perimeterx')>=0||src.indexOf('px-captcha')>=0||src.indexOf('arkoselabs')>=0||" +
                "src.indexOf('hcaptcha')>=0||src.indexOf('turnstile')>=0||src.indexOf('recaptcha')>=0||" +
                "src.indexOf('challenge')>=0)s.push('iframe '+(fr[i].src||'').slice(8,48));}" +
                "if(document.querySelector('px-widget'))s.push('px-widget');" +
                "if(document.querySelector('.turnstile')||document.querySelector('[name=cf-turnstile-response]'))s.push('turnstile');" +
                "var t=(document.body?document.body.innerText:'').toLowerCase();" +
                "if(t.indexOf('verify you are a human')>=0||t.indexOf('are you a human')>=0)s.push('human-text');" +
                "if(t.indexOf('two-step')>=0||t.indexOf('code we')>=0||t.indexOf('enter the code')>=0||t.indexOf('code sent')>=0)s.push('2fa-text');" +
                "return s.join(' / ');})()";

            // Снимок состояния страницы для журнала: раз в 15 с ожидания куки — куда ведёт
            // URL, жива ли кнопка, что написано на странице. Без него провал входа
            // выглядит как «тишина», и по log.txt нельзя понять, дошёл ли submit.
            private const string SnapshotJs =
                "(function(){var b=window.__ramLoginBtn;" +
                "return JSON.stringify({url:location.href," +
                "btn:(b?(b.isConnected?(b.disabled?'disabled':'enabled'):'detached'):'nobtn')," +
                "txt:(document.body?document.body.innerText:'').replace(/\\s+/g,' ').slice(0,180)});})()";

            private async Task RunAsync()
            {
                _Start = DateTime.UtcNow;
                double LastSnap = -100;
                string LastSnapText = "";
                try
                {
                    var Options = new CoreWebView2EnvironmentOptions
                    {
                        AdditionalBrowserArguments = "--no-first-run --no-default-browser-check"
                    };
                    CoreWebView2Environment Env = await CoreWebView2Environment.CreateAsync(null, _ProfileDir, Options);
                    await _Web.EnsureCoreWebView2Async(Env);
                    CoreWebView2 Core = _Web.CoreWebView2;
                    Core.Settings.AreDefaultContextMenusEnabled = false;
                    Core.Settings.AreDevToolsEnabled = false;
                    Core.Settings.IsStatusBarEnabled = false;

                    string Before = await SecurityCookieAsync(Core);
                    Say("Открываю https://www.roblox.com/login …");
                    _Web.Source = new Uri("https://www.roblox.com/login");

                    var Loaded = new TaskCompletionSource<bool>();
                    EventHandler<CoreWebView2NavigationCompletedEventArgs> OnCompleted = null;
                    OnCompleted = (S, E) => Loaded.TrySetResult(true);
                    Core.NavigationCompleted += OnCompleted;
                    await Task.WhenAny(Loaded.Task, Task.Delay(40000));

                    // Ждём появления полей: набор в ещё не отрисованную форму — главная
                    // причина «поле не приняло ввод» на первой попытке.
                    await WaitForFieldsAsync(Core, "#login-username", "#login-password");

                    if (!string.IsNullOrEmpty(_User))
                        await TypeIntoAsync(Core, "#login-username", _User);
                    if (!string.IsNullOrEmpty(_Pass))
                        await TypeIntoAsync(Core, "#login-password", _Pass);

                    await SubmitAsync(Core);

                    if (_SubmitWay.Contains("не нажимал"))
                        Say("Форму входа не отправлял: " + _SubmitWay + ". Если в окне форма "
                            + "входа или проверка — войди сам, я ловлю куку; когда войдёшь, "
                            + "нажми «Готово».");
                    else
                        Say("Отправил(а) форму (" + _SubmitWay + "). Жду куку сессии до " +
                            (_TimeoutMs / 60000) + " мин. Если Roblox попросит код из письма или " +
                            "проверку — сделай это в окне, потом «Готово».");

                    DateTime Deadline = _Start.AddMilliseconds(_TimeoutMs);
                    bool Asked = false;
                    string LastUrl = "";
                    while (DateTime.UtcNow < Deadline && !IsDisposed)
                    {
                        if (_PollNow) _PollNow = false;
                        else await Task.Delay(2000);

                        try
                        {
                            double El = (DateTime.UtcNow - _Start).TotalSeconds;
                            if (El - LastSnap >= 15)
                            {
                                LastSnap = El;
                                string Snap = (await Core.ExecuteScriptAsync(SnapshotJs) ?? "").Replace("\\", "").Replace("\"", "");
                                if (Snap.Length > 4 && Snap != "null" && Snap != LastSnapText)
                                {
                                    LastSnapText = Snap;
                                    _Log("состояние: " + Snap);
                                }
                            }
                        }
                        catch { }

                        string Now = await SecurityCookieAsync(Core);
                        if (!string.IsNullOrEmpty(Now) && Now != Before)
                        {
                            Result = WebView2LoginResult.Ok(Now);
                            Say("Кука сессии получена.");
                            // Захватили куку — вычищаем её из профиля, чтобы сессия не жила
                            // в wv2-profile и не оставляла Роблоксу лишний след.
                            await ClearCookiesAsync(Core);
                            break;
                        }

                        try
                        {
                            // Страница ушла с /login — вход сработал или Роблокс выкинул на
                            // другую форму: сообщаем и продолжаем ждать куку.
                            string Url = Core.Source ?? "";
                            if (!string.IsNullOrEmpty(Url) && Url != LastUrl)
                            {
                                if (LastUrl.Length > 0 && !Url.Contains("/login"))
                                    Say("Страница сменилась на: " + Url);
                                LastUrl = Url;
                            }

                            // Челлендж на странице — один раз говорим, что делать руками.
                            if (!_ChallengeSaid)
                            {
                                string Ch = (await Core.ExecuteScriptAsync(ChallengeJs) ?? "").Replace("\"", "");
                                if (!string.IsNullOrEmpty(Ch) && Ch != "null")
                                {
                                    _ChallengeSaid = true;
                                    Say("На странице проверка («" + Ch + "») — пройди её в окне, " +
                                        "я жду куку сессии; когда войдёшь, можно нажать «Готово».");
                                }
                            }

                            // Роблокс отверг вход — сообщаем сразу, не ждя таймаута.
                            string Text = await Core.ExecuteScriptAsync(
                                "(document.body ? document.body.innerText : '').slice(0, 4000)");
                            if (Text != null)
                            {
                                string Low = Text.ToLowerInvariant();
                                if (Low.Contains("unknown error"))
                                {
                                    Result = WebView2LoginResult.Fail(
                                        "Роблокс ответил «An unknown error occurred» — вход отвергнут. " +
                                        "Чаще всего это лимит на частоту входов: слишком много попыток " +
                                        "с этого IP/аккаунта подряд. Подождать 10–15 минут и повторить; " +
                                        "если повторится — войти один раз руками в обычном браузере.");
                                    Say("Роблокс отверг вход («unknown error») — скорее всего лимит попыток. Завершаю.");
                                    break;
                                }
                                if (Low.Contains("incorrect username") || Low.Contains("wrong password") ||
                                    Low.Contains("неверн") || Low.Contains("не верн"))
                                {
                                    Result = WebView2LoginResult.Fail(
                                        "Роблокс отверг логин или пароль (страница входа это пишет сама).");
                                    Say("Роблокс отверг данные — завершаю.");
                                    break;
                                }
                                if (Low.Contains("try again later") || Low.Contains("too many") ||
                                    Low.Contains("temporarily") && Low.Contains("blocked"))
                                {
                                    Result = WebView2LoginResult.Fail(
                                        "Роблокс попросил подождать (лимит попыток входа). Повторить через 10–15 минут.");
                                    Say("Лимит попыток входа — завершаю.");
                                    break;
                                }
                            }
                        }
                        catch { }

                        if (!Asked && (DateTime.UtcNow - _Start).TotalSeconds > 30)
                        {
                            Asked = true;
                            Say("Куки пока нет. Если в окне просьба ввести код из письма, телефонный код или " +
                                "пройти проверку — сделай это в окне; когда войдёшь, нажми «Готово».");
                        }
                    }

                    if (Result == null)
                        Result = WebView2LoginResult.Fail("Не дождались куки сессии за отведённое время.");
                }
                catch (Exception E)
                {
                    Result = WebView2LoginResult.Fail("Сбой встроенного браузера: " + E.Message);
                    _Log?.Invoke(Result.FailReason);
                }
                finally
                {
                    try { Close(); } catch { }
                }
            }
        }
    }
}