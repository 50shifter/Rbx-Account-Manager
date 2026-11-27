using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class Vendor : PuppeteerExtraPlugin
    {
        private readonly StealthVendorSettings _settings;

        public Vendor(StealthVendorSettings settings = null)
            : base("stealth-vendor")
        {
            _settings = settings ?? new StealthVendorSettings("Google Inc.");
        }

        protected internal override async Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("Vendor.js");
            await page.EvaluateFunctionOnNewDocumentAsync(script, _settings.Vendor);
        }
    }

    public class StealthVendorSettings : IPuppeteerExtraPluginOptions
    {
        public StealthVendorSettings(string vendor)
        {
            Vendor = vendor;
        }

        public string Vendor { get; }
    }
}
