using System;
using System.IO;
using System.Reflection;

namespace PuppeteerExtraSharp.Utils
{
    public static class ResourcesReader
    {
        public static string ReadFile(string path, Assembly customAssembly = null)
        {
            Assembly assembly = customAssembly ?? Assembly.GetExecutingAssembly();
            Stream stream = assembly.GetManifestResourceStream(path);
            if (stream == null)
                throw new FileNotFoundException("File with path " + path + " not found!");
            using (StreamReader reader = new StreamReader(stream))
            {
                return reader.ReadToEnd();
            }
        }
    }
}
