using Hypera.VirtualFs;

namespace Hypera.Compiler;

public sealed partial class ErbProjectCompiler
{
    private static List<string> DiscoverErhFiles(
        IVirtualFileSystem vfs,
        ErbPreprocessor preprocessor,
        HashSet<string> seenFiles)
    {
        var result = new List<string>();
        foreach (string root in new[] { "ERH", "ERB", "" })
        {
            if (root.Length > 0 && !vfs.DirectoryExists(root))
            {
                continue;
            }

            if (root.Length == 0 && (vfs.DirectoryExists("ERH") || vfs.DirectoryExists("ERB")))
            {
                foreach (string f in vfs.EnumerateFiles("", "*.erh", recursive: false))
                {
                    if (!f.EndsWith(".erh", StringComparison.OrdinalIgnoreCase)
                        || f.Contains('/')
                        || f.Contains('\\'))
                    {
                        continue;
                    }

                    if (seenFiles.Add(f))
                    {
                        result.Add(f);
                    }
                }

                continue;
            }

            foreach (string f in preprocessor.DiscoverScriptFiles(vfs, root, ".ERH"))
            {
                if (seenFiles.Add(f))
                {
                    result.Add(f);
                }
            }
        }

        return result;
    }

    private static List<string> DiscoverErbFiles(
        IVirtualFileSystem vfs,
        ErbPreprocessor preprocessor,
        HashSet<string> seenFiles)
    {
        var result = new List<string>();
        if (vfs.DirectoryExists("ERB"))
        {
            foreach (string f in preprocessor.DiscoverScriptFiles(vfs, "ERB", ".ERB"))
            {
                if (seenFiles.Add(f))
                {
                    result.Add(f);
                }
            }
        }

        if (result.Count == 0)
        {
            foreach (string f in preprocessor.DiscoverScriptFiles(vfs, "", ".ERB"))
            {
                if (seenFiles.Add(f))
                {
                    result.Add(f);
                }
            }
        }

        return result;
    }
}
