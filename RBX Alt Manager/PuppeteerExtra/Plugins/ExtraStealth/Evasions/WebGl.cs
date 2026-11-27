using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class WebGl : PuppeteerExtraPlugin
    {
        private readonly StealthWebGLOptions _options;

        public WebGl(StealthWebGLOptions options = null)
            : base("stealth-webGl")
        {
            _options = options ?? new StealthWebGLOptions("Intel Inc.", "Intel Iris OpenGL Engine");
        }

        protected internal override async Task OnPageCreatedAsync(IPage page)
        {
            string script = StealthUtils.GetScript("WebGL.js");
            await page.EvaluateFunctionOnNewDocumentAsync(script, _options.Vendor, _options.Renderer);
        }
    }

    public class StealthWebGLOptions : IPuppeteerExtraPluginOptions
    {
        public StealthWebGLOptions(string vendor, string renderer)
        {
            Vendor = vendor;
            Renderer = renderer;
        }

        public string Vendor { get; }
        public string Renderer { get; }
    }
}
