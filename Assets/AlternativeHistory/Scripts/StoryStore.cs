using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace AlternativeHistory
{
    public sealed class StoryStore
    {
        private readonly string directory;
        private readonly object gate = new object();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public StoryStore(string directory)
        {
            this.directory = Path.GetFullPath(directory);
        }

        public List<StoryProject> List()
        {
            var projects = new List<StoryProject>();
            lock (gate)
            {
                Directory.CreateDirectory(directory);
                foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
                {
                    if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string id = Path.GetFileNameWithoutExtension(path);
                    if (!IsProjectId(id)) continue;
                    projects.Add(Load(path, id));
                }
            }

            return projects.OrderByDescending(project => Timestamp(project.updatedAt))
                .ThenBy(project => project.id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public void Save(StoryProject project)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            string path = ProjectPath(project.id);
            ValidateProject(project, project.id);
            string json = JsonUtility.ToJson(project, true);

            lock (gate)
            {
                Directory.CreateDirectory(directory);
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    byte[] data = Utf8.GetBytes(json);
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(data, 0, data.Length);
                        stream.Flush(true);
                    }

                    if (File.Exists(path))
                        File.Replace(temporary, path, null);
                    else
                        File.Move(temporary, path);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
        }

        public void Delete(string id)
        {
            string path = ProjectPath(id);
            lock (gate)
            {
                if (Directory.Exists(directory)) File.Delete(path);
            }
        }

        private static StoryProject Load(string path, string id)
        {
            try
            {
                StoryProject project = JsonUtility.FromJson<StoryProject>(File.ReadAllText(path, Utf8));
                ValidateProject(project, id);
                return project;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is InvalidDataException)
            {
                throw new InvalidDataException($"Файл проекта {id}.json повреждён.", exception);
            }
        }

        private static void ValidateProject(StoryProject project, string id)
        {
            if (project == null || project.schema != 1
                || !string.Equals(project.id, id, StringComparison.OrdinalIgnoreCase)
                || project.revisions == null || project.revisions.Count == 0)
                throw new InvalidDataException("Некорректная структура проекта.");

            StoryCore.ValidateInput(project.premise, project.preference);
            StoryCore.ValidateVisualStyle(project.visualStyle);
            var revisions = new HashSet<int>();
            foreach (StoryRevision revision in project.revisions)
            {
                if (revision == null || revision.number <= 0 || !revisions.Add(revision.number)
                    || revision.events == null || revision.events.Count != StoryCore.EventCount)
                    throw new InvalidDataException("Некорректная структура ревизии.");
                StoryCore.ValidateEvents(revision.events);
            }

            if (!revisions.Contains(project.activeRevision))
                throw new InvalidDataException("Активная ревизия проекта не найдена.");
        }

        private string ProjectPath(string id)
        {
            if (!IsProjectId(id)) throw new ArgumentException("Некорректный идентификатор проекта.", nameof(id));
            return Path.Combine(directory, id + ".json");
        }

        private static bool IsProjectId(string id)
        {
            return Guid.TryParseExact(id, "D", out Guid guid)
                && string.Equals(id, guid.ToString("D"), StringComparison.OrdinalIgnoreCase);
        }

        private static DateTimeOffset Timestamp(string value)
        {
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? time
                : DateTimeOffset.MinValue;
        }
    }
}
