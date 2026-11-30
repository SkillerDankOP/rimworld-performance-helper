using System;
using System.IO;
using System.Linq;
using Verse;

namespace WaylithPerf;

internal static class SessionFolder
{
    private static string path;

    public static string Path
    {
        get
        {
            if (path == null)
            {
                string root = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "PerformanceHelper");
                path = System.IO.Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(path);
                Prune(root);
                Log.Message($"{PerfMod.Tag} session folder {path}");
            }
            return path;
        }
    }

    private const int KeepSessions = 30;

    private static void Prune(string root)
    {
        try
        {
            foreach (DirectoryInfo old in new DirectoryInfo(root).GetDirectories("20*").OrderByDescending(d => d.Name).Skip(KeepSessions))
            {
                old.Delete(true);
            }
        }
        catch (Exception e)
        {
            Log.Warning($"{PerfMod.Tag} could not prune old sessions: {e.Message}");
        }
    }

    public static StreamWriter Open(string name, string header)
    {
        var writer = new StreamWriter(System.IO.Path.Combine(Path, name), false);
        if (header != null)
        {
            writer.WriteLine(header);
        }
        return writer;
    }
}
