using log4net;
using Microsoft.Win32;
using RBX_Alt_Manager.Properties;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using WebSocketSharp;

namespace RBX_Alt_Manager
{
    static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>

        public static readonly ILog Logger = LogManager.GetLogger("Account Manager");

        // Фоновый шум браузера. Из «выстрелил и забыл» запуска браузера (конструктор Account,
        // AccountManager.ShowUrl) в несобранные исключения прилетает внутренность PuppeteerSharp:
        // обрыв контекста выполнения при навигации, закрытый таргет, потерянная сессия CDP.
        // Страница просто пережила навигацию во время опроса — это не падение. Раньше такое
        // писалось в log.txt как FATAL с полным дампом стек-трейса (сотни строк за эпизод), и
        // на фоне этого шума настоящее падение было не найти.
        private static DateTime _lastBenignNoiseUtc = DateTime.MinValue;

        private static readonly string[] BenignNoiseSigns = new[]
        {
            "Execution Context was destroyed",
            "Cannot find context with specified id",
            "Target closed",
            "Session closed",
            "Navigation interrupted",
            "Protocol error"
        };

        private static bool IsBenignBrowserNoise(Exception ex)
        {
            for (Exception E = ex; E != null; E = E.InnerException == E ? null : E.InnerException)
            {
                string Text = (E.GetType().FullName ?? "") + " " + (E.Message ?? "");
                foreach (string Sign in BenignNoiseSigns)
                    if (Text.IndexOf(Sign, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }

            return false;
        }

        private static string BenignNoiseText(Exception ex)
        {
            Exception E = ex;
            while (E.InnerException != null && E.InnerException != E) E = E.InnerException;
            return E.GetType().Name + ": " + (E.Message ?? "").Split('\n')[0].Trim();
        }
        static readonly object CrashLogLock = new object();

        static void LogCrash(string Source, Exception ex)
        {
            try { Logger.Fatal("UNHANDLED EXCEPTION from " + Source + ":\r\n" + ex); } catch { }
            try
            {
                lock (CrashLogLock)
                {
                    File.AppendAllText(Path.Combine(Environment.CurrentDirectory, "crash.log"),
                        string.Format("===== {0:yyyy-MM-dd HH:mm:ss} [{1}] =====\r\n{2}\r\n\r\n", DateTime.Now, Source, ex));
                }
            }
            catch { }
        }
        public static bool Closed = false; // RobloxProcess.cs would cause the program to chill in the background as long roblox was also running
        public static bool Elevated;
        public static float Scale
        {
            get
            {
                float _Scale = (AccountManager.General != null && AccountManager.General.Exists("WindowScale")) ? AccountManager.General.Get<float>("WindowScale") : 0f;

                if (_Scale > 3f) AccountManager.General.RemoveProperty("WindowScale");

                if (_Scale > 0 && _Scale <= 3)
                    return AccountManager.General.Get<float>("WindowScale");

                return 1f;
            }
        }

        public static bool ScaleFonts
        {
            get
            {
                if (AccountManager.General != null && AccountManager.General.Exists("ScaleFonts"))
                    return AccountManager.General.Get<bool>("ScaleFonts");

                return true;
            }
        }

#if !DEBUG
        private static readonly Mutex mutex = new Mutex(true, "{93b3858f-3dac-4dc0-99cb-0476efc5adce}");
#endif

        [STAThread]
        static void Main(params string[] Arguments)
        {
            int Stupid = 1337;

            try
            {
                if (Directory.GetParent(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)).FullName.Contains(Path.GetTempPath().Remove(Path.GetTempPath().Length - 1)))
                {
                    MessageBox.Show("Roblox Account Manager нужно распаковать из архива — иначе он работает некорректно!", "Roblox Account Manager", MessageBoxButtons.OK);
                    Environment.Exit(Stupid);
                }
            }
            catch { }

            try
            {
                if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                    Elevated = true;

                // MessageBox.Show("Часть функций может не работать, если менеджер запущен от администратора!", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error); // I don't think this is an issue anymore
            }
            catch { }

#if DEBUG
            bool IsAutoUpdater = true;
#else
            bool IsAutoUpdater = Application.ExecutablePath.EndsWith("Auto Update.exe");
#endif

            if (!IsAutoUpdater && !File.Exists($"{Application.ExecutablePath}.config"))
            {
                var Parent = Directory.GetParent(Application.ExecutablePath);
                var Files = Parent.GetFiles();

                if (!File.Exists(Path.Combine(Parent.FullName, "AccountData.json")) && Files.Length > 1)
                {
                    if (!Utilities.YesNoPrompt("Roblox Account Manager", "It is recommended you install Roblox Account Manager to it's own folder", "Skip this check and install here anyways?", false))
                        Environment.Exit(4);
                }
            }

            if (Arguments.Length == 1 && Arguments[0] == "-update")
            {
                if (!IsAutoUpdater)
                {
                    string AFN = Path.Combine(Directory.GetCurrentDirectory(), "Auto Update.exe");

                    File.WriteAllBytes(AFN, File.ReadAllBytes(Application.ExecutablePath));
                    Process.Start(AFN, "-update");
                    Environment.Exit(2);
                }

                static void StartUpdater() {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new Auto_Update.AutoUpdater());
                }

                if (!Elevated)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(Application.ExecutablePath) { Arguments = "-update", Verb = "runas" });
                        Environment.Exit(0);
                    }
                    catch{ StartUpdater(); }
                }
                else
                    StartUpdater();

                return;
            }

            // Crashes must never be silent: log the full exception to log.txt and crash.log,
        // and for UI-thread errors report them to the user instead of dying without a trace.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) =>
        {
            LogCrash("UI thread (caught, app continues)", e.Exception);
            try
            {
                MessageBox.Show("Roblox Account Manager столкнулся с непредвиденной ошибкой:\n\n" + e.Exception.Message +
                    "\n\nFull details were saved to log.txt and crash.log. The app will keep running.",
                    "Roblox Account Manager - Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Exception ex = e.ExceptionObject as Exception;
            if (ex == null) ex = new Exception("Non-exception object: " + (e.ExceptionObject ?? "<null>"));
            LogCrash("AppDomain (FATAL - process is terminating)", ex);
        };
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            if (IsBenignBrowserNoise(e.Exception))
            {
                DateTime NoiseNow = DateTime.UtcNow;
                if ((NoiseNow - _lastBenignNoiseUtc).TotalSeconds >= 60)
                {
                    _lastBenignNoiseUtc = NoiseNow;
                    Logger.Warn("Фоновая задача браузера: " + BenignNoiseText(e.Exception) +
                        " — страница пережила навигацию во время опроса, это не падение (одинаковые сообщения гасятся 60 с)");
                }

                e.SetObserved();
                return;
            }

            if (e.Exception != null) LogCrash("unobserved task exception", e.Exception);
            e.SetObserved();
        };

        Application.ApplicationExit += (s, e) => Closed = true;

            if (!File.Exists(Path.Combine(Environment.CurrentDirectory, "RAMTheme.ini")))
                File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "RAMTheme.ini"), Resources.DefaultTheme);

            if (!(Arguments.Length == 1 && Arguments[0] == "-restart"))
            {
                // Compare the on-disk files directly with the embedded copies.
                // (The old check compared file hashes against hardcoded constants
                // that had drifted out of sync with the embedded bytes, forcing a
                // "config hash mismatch" rewrite + restart on every single launch.)
                string AppConfigPath = $"{Application.ExecutablePath}.config";
                string LogConfigPath = Path.Combine(Environment.CurrentDirectory, "log4.config");

                bool AppConfigValid = FileContentMatchesEmbedded(AppConfigPath, Resources.App);
                bool Log4ConfigValid = FileContentMatchesEmbedded(LogConfigPath, Resources.log4);

                if (!AppConfigValid || !Log4ConfigValid)
                {
                    Logger.Warn($"Restarting app due to config content mismatch, rewriting from embedded copy\n[App.config]  valid: {AppConfigValid}\n[log4.config] valid: {Log4ConfigValid}");

                    File.WriteAllBytes(AppConfigPath, Resources.App);
                    File.WriteAllBytes(LogConfigPath, Resources.log4);

                    Process.Start(Application.ExecutablePath, "-restart");
                    Environment.Exit(0);
                }
            }

            if (!File.Exists(Path.Combine(Environment.CurrentDirectory, "libsodium.dll")))
                File.WriteAllBytes(Path.Combine(Environment.CurrentDirectory, "libsodium.dll"), Resources.libsodium);

            const string subkey = @"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full\";

            using (var ndpKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32)?.OpenSubKey(subkey))
            {
                if (ndpKey == null || ndpKey.GetValue("Release") == null || (int)ndpKey.GetValue("Release") < 461808)
                {
                    if (MessageBox.Show("Не найден .NET Framework 4.7.2. Установить его сейчас?\n(Без него менеджер не работает)\nЕсли ошибка повторяется — переустановите менеджер полностью.", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                        Process.Start("https://dotnet.microsoft.com/en-us/download/dotnet-framework");
                }
            }

#if !DEBUG
            if (mutex.WaitOne(TimeSpan.Zero, true))
            {
#endif
                try
                {
                    string CookiesFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Roblox\LocalStorage\RobloxCookies.dat");
                    bool Apply773Fix = !(string.IsNullOrEmpty(CookiesFile) || !File.Exists(CookiesFile) || File.Exists(Path.Combine(Environment.CurrentDirectory, "no773fix.txt")));

                    if (!Apply773Fix) Logger.Error($"Not applying 773 error fix | Cookies File Exists: {File.Exists(CookiesFile)} | User No Fix File Exists: {File.Exists(Path.Combine(Environment.CurrentDirectory, "no773fix.txt"))}");

                    if (Apply773Fix) try { using (new FileStream(CookiesFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } } catch { Apply773Fix = false; } // Check if the file is already locked by another program

                    using (Apply773Fix ? new FileStream(CookiesFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
                    {
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        Application.Run(new AccountManager());
                    }
                }
#if DEBUG
            finally { }
#else
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
            else
                MessageBox.Show("Roblox Account Manager уже запущен!", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
#endif
        }

        // True when the file on disk is byte-identical to the embedded resource.
        // Replaces the old hardcoded-SHA256-constant check, which could never
        // detect drift between the constants and the embedded content.
        private static bool FileContentMatchesEmbedded(string Path, byte[] Embedded)
        {
            try
            {
                byte[] Disk = File.ReadAllBytes(Path);

                if (Disk.Length != Embedded.Length) return false;

                for (int I = 0; I < Disk.Length; I++)
                    if (Disk[I] != Embedded[I]) return false;

                return true;
            }
            catch { return false; }
        }
    }
}