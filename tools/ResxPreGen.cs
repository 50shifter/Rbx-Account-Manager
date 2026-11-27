using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Resources;

// Pre-compiles all .resx files of a project into .resources files with the same
// manifest names MSBuild's GenerateResource task would produce:
//   <RootNamespace>[.<folder...>].<name>.resources
// Built because the MSBuild resgen task cannot deserialize resx entries that need
// real (non-reference-assembly) types when building with the NuGet
// Microsoft.NETFramework.ReferenceAssemblies package (FrameworkPathOverride).
//
// Usage: ResxPreGen.exe <projectDir> <outDir> <rootNamespace> [extraRefDir1;extraRefDir2]

class ResxPreGen
{
    static string extraRefs;

    static Assembly Resolve(object s, ResolveEventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(extraRefs))
            {
                string name = new AssemblyName(e.Name).Name;
                foreach (string dir in extraRefs.Split(';'))
                {
                    string p = Path.Combine(dir, name + ".dll");
                    if (File.Exists(p))
                        return Assembly.LoadFrom(p);
                }
            }
        }
        catch { }
        return null; // fall through to normal (GAC) resolution
    }

    static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.WriteLine("Usage: ResxPreGen.exe <projectDir> <outDir> <rootNamespace> [extraRefDirs]");
            return 2;
        }

        string projDir = Path.GetFullPath(args[0]).TrimEnd('\\');
        string outDir = Path.GetFullPath(args[1]);
        string rootNs = args[2];
        extraRefs = args.Length > 3 ? args[3] : "";

        AppDomain.CurrentDomain.AssemblyResolve += Resolve;

        if (!Directory.Exists(outDir))
            Directory.CreateDirectory(outDir);

        string[] resxFiles = Directory.GetFiles(projDir, "*.resx", SearchOption.AllDirectories);
        int fails = 0;

        foreach (string resx in resxFiles)
        {
            string dir = Path.GetDirectoryName(resx);

            // skip anything under obj/ or bin/
            if (resx.IndexOf("\\obj\\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                resx.IndexOf("\\bin\\", StringComparison.OrdinalIgnoreCase) >= 0)
                continue;

            // Output file name: just the resx file name (unique per project). The LOGICAL
            // resource name is set per-item in the csproj via ManifestResourceName (it must match
            // the fully-qualified class name the designer code resolves, which does NOT always
            // mirror the folder layout, e.g. Nexus\AccountControl.resx -> RBX_Alt_Manager.Forms.AccountControl.resources).
            string manifest = Path.GetFileNameWithoutExtension(resx) + ".resources";
            string outRes = Path.Combine(outDir, manifest);

            string oldCwd = Environment.CurrentDirectory;
            Environment.CurrentDirectory = dir; // ResXFileRef relative paths resolve against CWD
            try
            {
                int n = 0;
                using (ResXResourceReader reader = new ResXResourceReader(resx))
                using (ResourceWriter writer = new ResourceWriter(outRes))
                {
                    foreach (DictionaryEntry entry in reader)
                    {
                        writer.AddResource(entry.Key.ToString(), entry.Value);
                        n++;
                    }
                }
                Console.WriteLine("OK  " + manifest + " (" + n + " entries)");
            }
            catch (Exception ex)
            {
                fails++;
                Console.WriteLine("FAIL " + resx + ": " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                Environment.CurrentDirectory = oldCwd;
            }
        }

        Console.WriteLine("Done: " + (resxFiles.Length - fails) + " ok, " + fails + " failed");
        return fails == 0 ? 0 : 1;
    }
}
