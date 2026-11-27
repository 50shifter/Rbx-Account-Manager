using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class Permissions : PuppeteerExtraPlugin
    {
        public Permissions()
            : base("stealth-permissions")
        {
        }

        protected internal override Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("Permissions.js");
            return StealthUtils.EvaluateOnNewPage(page, script);
        }
    }
}
