using System.Diagnostics;
using Xunit;

namespace Hypera.Tests.Hosts;

internal static class SuiteTestProcessHelper
{
    public static string LocateHyperaCliOutputDirectory() =>
        LocateProjectBinDirectory("Hypera.Cli", "hypera.dll");

    public static string LocateProjectBinDirectory(string projectName, string probeFile)
    {
        string testsBin = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string tfm = Path.GetFileName(testsBin);
        string? configDir = Path.GetDirectoryName(testsBin);
        string configName = configDir is not null ? Path.GetFileName(configDir) : "Release";

        string? repoRoot = FindRepoRoot(testsBin);
        if (repoRoot is not null)
        {
            string matchedConfig = Path.Combine(repoRoot, "src", projectName, "bin", configName, tfm);
            if (File.Exists(Path.Combine(matchedConfig, probeFile)))
            {
                return matchedConfig;
            }

            string projectBin = Path.Combine(repoRoot, "src", projectName, "bin");
            foreach (string cfg in new[] { configName, "Release", "Debug" }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string cfgPath = Path.Combine(projectBin, cfg);
                if (!Directory.Exists(cfgPath))
                {
                    continue;
                }

                string exactTfm = Path.Combine(cfgPath, tfm);
                if (File.Exists(Path.Combine(exactTfm, probeFile)))
                {
                    return exactTfm;
                }

                foreach (string tfmDir in Directory.GetDirectories(cfgPath))
                {
                    if (File.Exists(Path.Combine(tfmDir, probeFile)))
                    {
                        return tfmDir;
                    }
                }
            }
        }

        // Isolated ArtifactsPath layout: <ArtifactsPath>/bin/<Project>/<Config>
        string? binRoot = configDir is not null ? Path.GetDirectoryName(configDir) : null;
        if (!string.IsNullOrEmpty(binRoot) && !string.IsNullOrEmpty(tfm))
        {
            string candidate = Path.Combine(binRoot, projectName, tfm);
            if (File.Exists(Path.Combine(candidate, probeFile)))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not locate '{probeFile}' for '{projectName}' relative to '{AppContext.BaseDirectory}'.");
    }

    public static string? FindRepoRoot(string startDir)
    {
        DirectoryInfo? dir = new(startDir);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hypera.slnx")) ||
                Directory.Exists(Path.Combine(dir.FullName, "src", "Hypera.Cli")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    public static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDir, file);
            string destPath = Path.Combine(destinationDir, relative);
            string? destParent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destParent))
            {
                Directory.CreateDirectory(destParent);
            }

            File.Copy(file, destPath, overwrite: true);
        }
    }

    public static string RunProcess(string fileName, IEnumerable<string> arguments, string workingDirectory)
    {
        (int exitCode, string stdout, string stderr) = RunProcessCapturingExit(fileName, arguments, workingDirectory);
        Assert.True(
            exitCode == 0,
            $"Command '{fileName} {string.Join(' ', arguments)}' exited with {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        return stdout;
    }

    public static (int ExitCode, string Stdout, string Stderr) RunProcessCapturingExit(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000);
        return (proc.ExitCode, stdout, stderr);
    }

    public static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(entry, FileAttributes.Normal);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
