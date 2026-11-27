using System.Linq;
using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class Languages : PuppeteerExtraPlugin
    {
        public Languages(StealthLanguagesOptions options = null)
            : base("stealth-language")
        {
            Options = options ?? new StealthLanguagesOptions("en-US", "en");
        }

        public StealthLanguagesOptions Options { get; }

        protected internal override Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("Language.js");
            return StealthUtils.EvaluateOnNewPage(page, script, Options.Languages);
        }
    }

    public class StealthLanguagesOptions : IPuppeteerExtraPluginOptions
    {
        public StealthLanguagesOptions(params string[] languages)
        {
            Languages = languages.Cast<object>().ToArray();
        }

        public object[] Languages { get; }
    }
}
