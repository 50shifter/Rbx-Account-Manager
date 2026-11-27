// Vendored from https://github.com/Overmiind/Puppeteer-sharp-extra (MIT license), back-ported to
// C# 7.3 so it compiles inside the .NET Framework 4.7.2 app and binds against PuppeteerSharp 20.x.
//
// Why vendored: the pre-compiled PuppeteerExtraSharp 2.0.0 nuget package was deleted from nuget.org and
// its StealthPlugin is binary-incompatible with PuppeteerSharp 20.x (it calls the old
// Task IPage.EvaluateExpressionOnNewDocumentAsync(string) signature; 20.x returns
// Task<NewDocumentScriptEvaluation>), which crashes LaunchAsync with MissingMethodException.
//
// Differences from upstream master (3.1.0):
//  - C# 12 syntax (primary constructors, collection expressions, file-scoped namespaces) back-ported.
//  - net8-only APIs (ArgumentNullException.ThrowIfNull etc.) replaced with explicit checks.
//  - The UserAgent evasion is NOT included: the host app already overrides navigator.userAgent and
//    userAgentMetadata via Emulation.setUserAgentOverride, matching the actual downloaded Chrome
//    build. The upstream evasion calls Network.setUserAgentOverride with a parameter shape that
//    modern Chrome rejects (invalid schema), which would break launch.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PuppeteerExtraSharp.Plugins;
using PuppeteerSharp;

namespace PuppeteerExtraSharp
{
    public class PuppeteerExtra
    {
        private List<PuppeteerExtraPlugin> _plugins = new List<PuppeteerExtraPlugin>();

        public PuppeteerExtra Use(PuppeteerExtraPlugin plugin)
        {
            _plugins.Add(plugin);
            ResolveDependencies(plugin);
            plugin.OnPluginRegisteredAsync();
            return this;
        }

        public Task<IBrowser> LaunchAsync()
        {
            return LaunchAsync(new LaunchOptions());
        }

        public async Task<IBrowser> LaunchAsync(LaunchOptions options)
        {
            _plugins.ForEach(e => e.BeforeLaunchAsync(options));
            IBrowser browser = await Puppeteer.LaunchAsync(options);
            _plugins.ForEach(e => e.AfterLaunchAsync(browser));
            await OnStartAsync(new BrowserStartContext
            {
                StartType = StartType.Launch,
                IsHeadless = options.Headless
            }, browser);
            return browser;
        }

        public async Task<IBrowser> ConnectAsync(ConnectOptions options)
        {
            _plugins.ForEach(e => e.BeforeConnectAsync(options));
            IBrowser browser = await Puppeteer.ConnectAsync(options);
            _plugins.ForEach(e => e.AfterConnectAsync(browser));
            await OnStartAsync(new BrowserStartContext
            {
                StartType = StartType.Connect
            }, browser);
            return browser;
        }

        public T GetPlugin<T>() where T : PuppeteerExtraPlugin
        {
            return (T)_plugins.FirstOrDefault(e => e.GetType() == typeof(T));
        }

        private async Task OnStartAsync(BrowserStartContext context, IBrowser browser)
        {
            OrderPlugins();
            CheckPluginRequirements(context);
            await RegisterAsync(browser);
        }

        private void ResolveDependencies(PuppeteerExtraPlugin plugin)
        {
            List<PuppeteerExtraPlugin> dependencies = plugin.GetDependencies()?.ToList();
            if (dependencies == null || !dependencies.Any())
                return;

            foreach (PuppeteerExtraPlugin puppeteerExtraPlugin in dependencies)
            {
                Use(puppeteerExtraPlugin);

                List<PuppeteerExtraPlugin> plugDependencies = puppeteerExtraPlugin.GetDependencies()?.ToList();

                if (plugDependencies != null && plugDependencies.Any())
                    plugDependencies.ForEach(ResolveDependencies);
            }
        }

        private void OrderPlugins()
        {
            _plugins = _plugins.OrderBy(e => e.Requirements != null && e.Requirements.Contains(PluginRequirements.RunLast)).ToList();
        }

        private void CheckPluginRequirements(BrowserStartContext context)
        {
            foreach (PuppeteerExtraPlugin puppeteerExtraPlugin in _plugins)
            {
                if (puppeteerExtraPlugin.Requirements == null)
                    continue;

                foreach (PluginRequirements requirement in puppeteerExtraPlugin.Requirements)
                {
                    switch (context.StartType)
                    {
                        case StartType.Launch when requirement == PluginRequirements.HeadFul && context.IsHeadless:
                            throw new NotSupportedException(
                                $"Plugin - {puppeteerExtraPlugin.Name} is not supported in headless mode");
                        case StartType.Connect when requirement == PluginRequirements.Launch:
                            throw new NotSupportedException(
                                $"Plugin - {puppeteerExtraPlugin.Name} doesn't support connect");
                    }
                }
            }
        }

        private async Task RegisterAsync(IBrowser browser)
        {
            IPage[] pages = await browser.PagesAsync();

            browser.TargetCreated += async (sender, args) =>
            {
                _plugins.ForEach(e => e.OnTargetCreatedAsync(args.Target));
                if (args.Target.Type == TargetType.Page)
                {
                    IPage page = await args.Target.PageAsync();
                    _plugins.ForEach(async (e) => await e.OnPageCreatedAsync(page));
                }
            };

            foreach (PuppeteerExtraPlugin puppeteerExtraPlugin in _plugins)
            {
                browser.TargetChanged += (sender, args) => puppeteerExtraPlugin.OnTargetChangedAsync(args.Target);
                browser.TargetDestroyed += (sender, args) => puppeteerExtraPlugin.OnTargetDestroyedAsync(args.Target);
                browser.Disconnected += (sender, args) => puppeteerExtraPlugin.OnDisconnectedAsync();
                browser.Closed += (sender, args) => puppeteerExtraPlugin.OnCloseAsync();
                foreach (IPage page in pages) await puppeteerExtraPlugin.OnPageCreatedAsync(page);
            }
        }
    }
}
