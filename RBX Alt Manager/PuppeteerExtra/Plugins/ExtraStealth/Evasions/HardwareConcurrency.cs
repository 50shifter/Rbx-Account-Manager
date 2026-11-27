using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class HardwareConcurrency : PuppeteerExtraPlugin
    {
        public HardwareConcurrency(StealthHardwareConcurrencyOptions options = null)
            : base("stealth/hardwareConcurrency")
        {
            Options = options ?? new StealthHardwareConcurrencyOptions(4);
        }

        public StealthHardwareConcurrencyOptions Options { get; }

        protected internal override Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("HardwareConcurrency.js");
            return StealthUtils.EvaluateOnNewPage(page, script, Options.Concurrency);
        }
    }

    public class StealthHardwareConcurrencyOptions : IPuppeteerExtraPluginOptions
    {
        public StealthHardwareConcurrencyOptions(int concurrency)
        {
            Concurrency = concurrency;
        }

        public int Concurrency { get; }
    }
}
