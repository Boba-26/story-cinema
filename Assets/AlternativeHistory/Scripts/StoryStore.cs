using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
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

        private bool initialized;

        public List<StoryProject> List()
        {
            lock (gate)
            {
                EnsureInitialized();
                string rows = Execute("SELECT replace(encode(convert_to(document::text, 'UTF8'), 'base64'), chr(10), '') FROM public.projects;");
                return rows.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(row =>
                    {
                        var project = JsonUtility.FromJson<StoryProject>(Utf8.GetString(Convert.FromBase64String(row)));
                        if (!IsProjectId(project?.id)) throw new InvalidDataException("Некорректный идентификатор проекта.");
                        ValidateProject(project, project.id);
                        return project;
                    })
                    .OrderByDescending(project => Timestamp(project.updatedAt))
                    .ThenBy(project => project.id, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public void Save(StoryProject project)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));
            if (!IsProjectId(project.id)) throw new ArgumentException("Некорректный идентификатор проекта.", nameof(project));
            ValidateProject(project, project.id);
            lock (gate)
            {
                EnsureInitialized();
                Execute(InsertProject(project) + " ON CONFLICT (id) DO UPDATE SET document = EXCLUDED.document;");
            }
        }

        public void Delete(string id)
        {
            if (!IsProjectId(id)) throw new ArgumentException("Некорректный идентификатор проекта.", nameof(id));
            lock (gate)
            {
                EnsureInitialized();
                Execute($"DELETE FROM public.projects WHERE id = '{Guid.Parse(id):D}';");
            }
        }

        private void EnsureInitialized()
        {
            if (initialized) return;
            Execute(@"BEGIN;
SELECT pg_advisory_xact_lock(208144281, 1);
CREATE TABLE IF NOT EXISTS public.projects (
    id uuid PRIMARY KEY,
    document jsonb NOT NULL,
    CHECK (jsonb_typeof(document) = 'object' AND document ? 'id' AND (document->>'id')::uuid = id)
);
CREATE TABLE IF NOT EXISTS public.storage_migrations (name text PRIMARY KEY);
COMMIT;");
            if (Execute("SELECT 1 FROM public.storage_migrations WHERE name = 'legacy-json';").Trim() != "1")
            {
                var migration = new StringBuilder(@"BEGIN;
SELECT pg_advisory_xact_lock(208144281, 1);
");
                if (Directory.Exists(directory))
                {
                    foreach (string path in Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path, StringComparer.Ordinal))
                    {
                        string id = Path.GetFileNameWithoutExtension(path);
                        if (!IsProjectId(id)) continue;
                        var project = JsonUtility.FromJson<StoryProject>(File.ReadAllText(path, Utf8));
                        ValidateProject(project, id);
                        migration.Append(InsertProject(project))
                            .AppendLine(" WHERE NOT EXISTS (SELECT 1 FROM public.storage_migrations WHERE name = 'legacy-json') ON CONFLICT (id) DO NOTHING;");
                    }
                }
                migration.AppendLine("INSERT INTO public.storage_migrations(name) VALUES ('legacy-json') ON CONFLICT DO NOTHING;");
                migration.AppendLine("COMMIT;");
                Execute(migration.ToString());
            }
            initialized = true;
        }

        private static string InsertProject(StoryProject project)
        {
            // Only a parsed UUID and Base64 data are interpolated into SQL.
            string payload = Convert.ToBase64String(Utf8.GetBytes(JsonUtility.ToJson(project)));
            return $"INSERT INTO public.projects (id, document) SELECT '{Guid.Parse(project.id):D}', convert_from(decode('{payload}', 'base64'), 'UTF8')::jsonb";
        }

        private static string Execute(string sql)
        {
            string bundledClient = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "PostgreSQL", "17", "bin", "psql.exe");
            var start = new ProcessStartInfo
            {
                FileName = Setting("ALT_HISTORY_PSQL", File.Exists(bundledClient) ? bundledClient : "psql"),
                Arguments = "-X -w -q -A -t --set=ON_ERROR_STOP=1",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8
            };
            start.EnvironmentVariables["PGHOST"] = Setting("ALT_HISTORY_PGHOST", "127.0.0.1");
            start.EnvironmentVariables["PGPORT"] = Setting("ALT_HISTORY_PGPORT", "5432");
            start.EnvironmentVariables["PGDATABASE"] = Setting("ALT_HISTORY_PGDATABASE", "alternative_history");
            start.EnvironmentVariables["PGUSER"] = Setting("ALT_HISTORY_PGUSER", "alternative_history_app");
            start.EnvironmentVariables["PGCLIENTENCODING"] = "UTF8";
            start.EnvironmentVariables["PGCONNECT_TIMEOUT"] = "4";
            string localPassFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AlternativeHistory", "pgpass.conf");
            start.EnvironmentVariables["PGPASSFILE"] = Setting("ALT_HISTORY_PGPASSFILE",
                Setting("PGPASSFILE", File.Exists(localPassFile) ? localPassFile : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "postgresql", "pgpass.conf")));

            using var process = new Process { StartInfo = start };
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception e)
            {
                throw new IOException("Не удалось запустить psql. Установите клиент PostgreSQL или задайте ALT_HISTORY_PSQL.", e);
            }
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            var input = System.Threading.Tasks.Task.Run(() =>
            {
                using var writer = process.StandardInput;
                writer.WriteLine(sql);
            });
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                throw new IOException("PostgreSQL не ответил за 15 секунд.");
            }
            if (input.IsFaulted) _ = input.Exception;
            errors.GetAwaiter().GetResult();
            if (process.ExitCode == 2)
                throw new IOException("Не удалось подключиться к PostgreSQL. Проверьте запуск сервера и параметры ALT_HISTORY_PG.");
            if (process.ExitCode != 0)
                throw new IOException("PostgreSQL отклонил операцию с проектами. Проверьте права пользователя и журнал PostgreSQL.");
            input.GetAwaiter().GetResult();
            return output.GetAwaiter().GetResult();
        }

        private static string Setting(string name, string fallback)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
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
