using System.Collections.Generic;
using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class ContentWindow : PuppeteerExtraPlugin
    {
        public ContentWindow()
            : base("Iframe.ContentWindow")
        {
        }

        public override List<PluginRequirements> Requirements { get; } = new List<PluginRequirements> { PluginRequirements.RunLast };

        protected internal override Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("ContentWindow.js");
            return StealthUtils.EvaluateOnNewPage(page, script);
        }
    }
}
