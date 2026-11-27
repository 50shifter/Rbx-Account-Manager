using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using PuppeteerExtraSharp.Utils;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth
{
    internal static class StealthUtils
    {
        private static readonly ConcurrentDictionary<string, string> _scriptCache = new ConcurrentDictionary<string, string>();
        private static readonly string _scriptsNamespace = typeof(StealthUtils).Namespace + ".Scripts";

        public static Task EvaluateOnNewPage(IPage page, string script, params object[] args)
        {
            if (page == null) throw new ArgumentNullException(nameof(page));
            if (string.IsNullOrWhiteSpace(script)) throw new ArgumentException("script", nameof(script));

            return page.IsClosed
                ? Task.CompletedTask
                : page.EvaluateFunctionOnNewDocumentAsync(script, args);
        }

        public static string GetScript(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name", nameof(name));

            return _scriptCache.GetOrAdd(name, n => ResourcesReader.ReadFile(BuildResourceName(n)));
        }

        private static string BuildResourceName(string name)
        {
            return _scriptsNamespace + "." + name;
        }
    }
}
