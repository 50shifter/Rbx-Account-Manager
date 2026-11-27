using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class LoadTimes : PuppeteerExtraPlugin
    {
        public LoadTimes()
            : base("stealth-loadTimes")
        {
        }

        protected internal override Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("LoadTimes.js");
            return StealthUtils.EvaluateOnNewPage(page, script);
        }
    }
}
