using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class PluginEvasion : PuppeteerExtraPlugin
    {
        public PluginEvasion()
            : base("stealth-pluginEvasion")
        {
        }

        protected internal override async Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("Plugin.js");
            await StealthUtils.EvaluateOnNewPage(page, script);
        }
    }
}
