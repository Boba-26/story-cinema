using System.IO;
using UnityEngine;

namespace AlternativeHistory
{
    internal static class ProjectPaths
    {
        internal static string Root { get; } = FindRoot();

        private static string FindRoot()
        {
            var applicationDirectory = new DirectoryInfo(Path.GetDirectoryName(Application.dataPath));
            for (var directory = applicationDirectory; directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "ProjectSettings", "ProjectVersion.txt")))
                    return directory.FullName;
                if (Directory.Exists(Path.Combine(directory.FullName, "LocalModels")) ||
                    Directory.Exists(Path.Combine(directory.FullName, "Tools")))
                    return directory.FullName;
            }

            return applicationDirectory.FullName;
        }
    }
}
