using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class WebDriver : PuppeteerExtraPlugin
    {
        public WebDriver()
            : base("stealth-webDriver")
        {
        }

        protected internal override async Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("WebDriver.js");
            await page.EvaluateFunctionOnNewDocumentAsync(script);
        }

        protected internal override Task BeforeLaunchAsync(LaunchOptions options)
        {
            List<string> args = options.Args.ToList();
            int idx = args.FindIndex(e => e.StartsWith("--disable-blink-features="));
            if (idx != -1)
            {
                string arg = args[idx];
                args[idx] = arg + ", AutomationControlled";
                return Task.CompletedTask;
            }

            args.Add("--disable-blink-features=AutomationControlled");
            options.Args = args.ToArray();

            return Task.CompletedTask;
        }
    }
}
