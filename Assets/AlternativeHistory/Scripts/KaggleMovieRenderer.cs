using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace AlternativeHistory
{
    public static class KaggleMovieRenderer
    {
        private static string CurrentCli => Path.Combine(ProjectPaths.Root, "Tools", "KaggleCurrent", "Scripts", "kaggle.exe");
        private const string RuntimeSlug = "alternative-history-flux3-runtime-v1";
        private const string DefaultStyle = "A single coherent series of hand-colored historical book illustrations. " +
            "Fine dark ink outlines, sparse hatching, softly textured warm ivory paper, flat controlled color washes, " +
            "a restricted palette of ochre, brick red, dusty blue, muted olive and umber. Strong readable silhouettes, " +
            "quiet negative space, historically plausible materials and dress. Avoid photo styling, oversaturated colors, " +
            "collage, lettering, colored borders and excessive detail.";
        private const string RendererName = "FLUX.3 Image Klein Base · Kaggle";

        [Serializable]
        private sealed class Shot
        {
            public int number;
            public string image;
        }

        [Serializable]
        private sealed class Job
        {
            public string id;
            public string runtime;
            public Shot[] shots;
            public string style;
        }

        [Serializable]
        private sealed class Metadata
        {
            public string id;
            public string title;
            public string code_file = "render.py";
            public string language = "python";
            public string kernel_type = "script";
            public bool is_private = true;
            public bool enable_gpu = true;
            public bool enable_internet = false;
            public string[] kernel_sources;
        }

        [Serializable]
        private sealed class Receipt
        {
            public string id;
            public int frameCount;
        }

        public static string StyleCacheSuffix(string visualStyle)
        {
            if (string.IsNullOrWhiteSpace(visualStyle)) return string.Empty;
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(ArtDirection(visualStyle)));
            return "-style-" + BitConverter.ToString(hash, 0, 16).Replace("-", "").ToLowerInvariant();
        }

        public static string ArtDirection(string visualStyle)
        {
            string style = MovieIllustrator.RemoveTextRequests(StoryCore.ValidateVisualStyle(visualStyle));
            if (style.Length == 0) return DefaultStyle;
            return "Use this visual style consistently throughout the film: " + style + ". " +
                "Keep people and objects recognizable, use a clear composition and readable silhouettes, " +
                "and preserve the historical setting, clothing and materials described for the scene. " +
                "No lettering, watermarks or collage.";
        }

        public static async Task GenerateAsync(MoviePlan plan, string visualStyle, string frameFolder, string workerSource,
            Action<string, float> progress, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(workerSource))
                throw new IOException("В сборке отсутствует программа генерации кадров Kaggle.");
            var shots = plan.shots.Select(shot => new Shot { number = shot.number, image = MovieIllustrator.RemoveTextRequests(shot.image) }).ToArray();
            if (shots.Length != StoryCore.EventCount || shots.Where((shot, index) => shot.number != index + 1).Any())
                throw new IOException("Номера кадров для Kaggle должны идти подряд.");

            string cli = Environment.GetEnvironmentVariable("ALT_HISTORY_KAGGLE_CLI");
            if (string.IsNullOrWhiteSpace(cli))
            {
                string legacy = Path.Combine(ProjectPaths.Root, "Tools", "Kaggle", "Scripts", "kaggle.exe");
                cli = File.Exists(CurrentCli) ? CurrentCli : File.Exists(legacy) ? legacy : "kaggle.exe";
            }
            string owner = Environment.GetEnvironmentVariable("ALT_HISTORY_KAGGLE_OWNER")?.Trim();
            if (string.IsNullOrEmpty(owner))
            {
                string config = await RunAsync(cli, token, "config", "view");
                owner = Regex.Match(config, @"(?im)^\s*-\s*username\s*:\s*([a-z0-9][a-z0-9_-]*)\s*$").Groups[1].Value;
            }
            if (!Regex.IsMatch(owner ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9_-]*\z"))
                throw new IOException("Kaggle CLI не сообщил имя аккаунта. Войди в Kaggle или задай ALT_HISTORY_KAGGLE_OWNER.");

            string runtime = owner + "/" + RuntimeSlug;
            string style = ArtDirection(visualStyle);
            string statePath = Path.Combine(frameFolder, "kaggle-job.json");
            var active = File.Exists(statePath) ? JsonUtility.FromJson<Job>(File.ReadAllText(statePath)) : null;
            if (active == null || !Guid.TryParseExact(active.id, "N", out _) ||
                !string.Equals(active.runtime, runtime, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(active.style, style, StringComparison.Ordinal))
            {
                active = new Job { id = Guid.NewGuid().ToString("N"), runtime = runtime, shots = shots, style = style };
                WriteAtomic(statePath, JsonUtility.ToJson(active));
            }

            string slug = "film-" + active.id;
            string notebook = owner + "/" + slug;
            string work = Path.Combine(frameFolder, "kaggle-" + active.id);
            Directory.CreateDirectory(work);
            string output = Path.Combine(work, "output");
            string submitted = Path.Combine(work, "submitted");
            string statusText = null;
            if (!File.Exists(submitted))
            {
                progress("Проверяю задание Kaggle…", 42);
                statusText = await RunAsync(cli, token, true, "kernels", "status", notebook);
                if (statusText == null)
                {
                    progress("Проверяю подготовленную модель на Kaggle…", 43);
                    await CheckRuntimeAsync(cli, runtime, token);

                    string job = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonUtility.ToJson(active)));
                    WriteAtomic(Path.Combine(work, "render.py"),
                        "import base64\nimport json\nJOB = json.loads(base64.b64decode('" + job + "'))\n" + workerSource);
                    WriteAtomic(Path.Combine(work, "kernel-metadata.json"),
                        JsonUtility.ToJson(new Metadata
                        {
                            id = notebook,
                            title = slug,
                            kernel_sources = new[] { active.runtime },
                        }));

                    progress("Отправляю описания сцен в Kaggle…", 44);
                    string help = await RunAsync(cli, token, "kernels", "push", "--help");
                    string pushed = help.Contains("--accelerator")
                        ? await RunAsync(cli, token, "kernels", "push", "-p", work, "-t", "5400",
                            "--accelerator", "NvidiaTeslaT4")
                        : await RunAsync(cli, token, "kernels", "push", "-p", work, "-t", "5400");
                    if (!Regex.IsMatch(pushed, @"(?i)successfully pushed|view the run|run url"))
                        throw new IOException("Kaggle не подтвердил запуск. При повторе Unity проверит это же задание.");
                }
                WriteAtomic(submitted, "ok");
            }

            var watch = Stopwatch.StartNew();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                statusText ??= await RunAsync(cli, token, "kernels", "status", notebook);
                string status = ParseStatus(statusText);
                if (status == "complete" || status == "completed") break;
                if (status == "cancelled" || status == "canceled" || status == "cancel_acknowledged")
                {
                    File.Delete(statePath);
                    throw new IOException("Задание Kaggle отменено. При повторной сборке фильма приложение создаст новое задание.");
                }

                if (status == "error" || status == "failed")
                {
                    File.Delete(statePath);
                    string log = null;
                    try { log = await RunAsync(cli, token, "kernels", "logs", notebook); }
                    catch (IOException) { }
                    if (log?.Contains("AH_KAGGLE_GPU_MISSING") == true)
                        throw new IOException("Kaggle запустил задание без GPU. Проверь подтверждение номера "
                            + "и доступ к ускорителям в https://www.kaggle.com/settings, затем собери фильм снова.");
                    throw new IOException("Kaggle завершил генерацию с ошибкой. Открой журнал задания: https://www.kaggle.com/code/" + notebook);
                }
                if (watch.Elapsed >= TimeSpan.FromMinutes(100))
                    throw new IOException("Kaggle ещё не закончил. При повторном открытии фильма Unity продолжит ждать это задание.");

                string timer = watch.Elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
                progress(status == "running" ? "Kaggle рисует кадры · " + timer : "Жду запуска Kaggle · " + timer, 58);
                await Task.Delay(TimeSpan.FromSeconds(15), token);
                statusText = null;
            }

            progress("Скачиваю иллюстрации из Kaggle…", 84);
            Directory.CreateDirectory(output);
            await RunAsync(cli, token, "kernels", "output", notebook, "-p", output, "-o", "-q");
            string receiptPath = Path.Combine(output, "complete.json");
            var receipt = File.Exists(receiptPath) && new FileInfo(receiptPath).Length < 4096
                ? JsonUtility.FromJson<Receipt>(File.ReadAllText(receiptPath)) : null;
            if (receipt?.id != active.id || receipt.frameCount != shots.Length)
                throw new IOException("Kaggle не вернул подтверждение именно для этого фильма. Проверь журнал задания.");
            foreach (var shot in shots)
            {
                string name = $"frame-{shot.number:00}.png";
                ValidateFrame(Path.Combine(output, name));
            }
            foreach (var shot in shots)
            {
                token.ThrowIfCancellationRequested();
                string name = $"frame-{shot.number:00}.png";
                string final = Path.Combine(frameFolder, name);
                WriteAtomic(Path.ChangeExtension(final, ".txt"), RendererName);
                if (!File.Exists(final)) File.Move(Path.Combine(output, name), final);
                progress($"Загружено кадров: {shot.number}/{shots.Length}", 90 + 10f * shot.number / shots.Length);
            }
        }

        private static string ParseStatus(string text) => Regex
            .Match(text ?? "", "(?i)has status \"(?:[^\"]*\\.)?([a-z_]+)\"").Groups[1].Value.ToLowerInvariant();

        private static async Task CheckRuntimeAsync(string cli, string runtime, CancellationToken token)
        {
            string reply = await RunAsync(cli, token, true, "kernels", "status", runtime);
            string status = ParseStatus(reply);
            if (status == "complete" || status == "completed") return;

            string url = "https://www.kaggle.com/code/" + runtime;
            if (status == "queued" || status == "running" || status == "new_script")
                throw new IOException("Kaggle ещё готовит общую модель. Подожди завершения подготовки и снова нажми «Собрать фильм». " + url);
            if (reply == null)
                throw new IOException("В этом аккаунте Kaggle ещё не подготовлена общая модель для фильмов. " +
                    "Сначала нужно один раз подготовить и сохранить её в " + url);
            throw new IOException("Общая модель Kaggle не готова. Проверь журнал подготовки и запусти её повторно. " + url);
        }

        private static void ValidateFrame(string path)
        {
            if (!File.Exists(path)) throw new IOException("Kaggle вернул неполный комплект кадров.");
            var file = new FileInfo(path);
            if (file.Length < 57 || file.Length > 32 * 1024 * 1024)
                throw new IOException("Недопустимый размер файла PNG от Kaggle.");
            using var stream = file.OpenRead();
            var header = new byte[24];
            var footer = new byte[12];
            byte[] expected = { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82,
                0, 0, 5, 0, 0, 0, 2, 208 };
            byte[] end = { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 };
            if (stream.Read(header, 0, header.Length) != header.Length || !expected.SequenceEqual(header))
                throw new IOException("Кадр Kaggle должен быть PNG 1280×720.");
            stream.Seek(-footer.Length, SeekOrigin.End);
            if (stream.Read(footer, 0, footer.Length) != footer.Length || !end.SequenceEqual(footer))
                throw new IOException("Kaggle вернул повреждённый PNG.");
        }

        private static void WriteAtomic(string path, string value)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, value, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }

        private static Task<string> RunAsync(string cli, CancellationToken token, params string[] arguments) =>
            RunAsync(cli, token, false, arguments);

        private static async Task<string> RunAsync(string cli, CancellationToken token, bool allowMissing, params string[] arguments)
        {
            token.ThrowIfCancellationRequested();
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = cli,
                    Arguments = string.Join(" ", arguments.Select(Quote)),
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                },
            };
            process.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            string oauth = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".kaggle", "credentials.json");
            if (string.Equals(cli, CurrentCli, StringComparison.OrdinalIgnoreCase) && File.Exists(oauth) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KAGGLE_CONFIG_DIR")))
            {
                // This CLI checks the legacy key before OAuth. Keep it from shadowing the signed-in account.
                process.StartInfo.EnvironmentVariables["KAGGLE_CONFIG_DIR"] = Path.GetDirectoryName(
                    Path.GetDirectoryName(CurrentCli));
                process.StartInfo.EnvironmentVariables.Remove("KAGGLE_KEY");
            }
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new IOException("Не удалось запустить Kaggle CLI. Укажи путь к kaggle.exe в ALT_HISTORY_KAGGLE_CLI.");
            }
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(8));
            try
            {
                while (!process.HasExited) await Task.Delay(150, deadline.Token);
                string output = await stdout;
                string errors = await stderr;
                if (process.ExitCode == 0) return output;
                string message = output + "\n" + errors;
                if (allowMissing && (Regex.IsMatch(message, @"(?i)\b404\b|\bnot found\b")
                    || (arguments.Length == 3 && arguments[0] == "kernels" && arguments[1] == "status"
                        && message.Contains("Cannot access kernel '" + arguments[2] + "'")
                        && message.Contains("Permission 'kernels.get' was denied"))))
                    return null;
                if (Regex.IsMatch(message, @"(?i)\b401\b|\b403\b|unauthenticated|unauthorized|kaggle\.json"))
                    throw new IOException("Kaggle отклонил авторизацию. Обнови вход в Kaggle CLI и проверь доступ к GPU.");
                if (Regex.IsMatch(message, @"(?i)\b429\b|quota|limit exceeded"))
                    throw new IOException("Kaggle ограничил запрос или исчерпал квоту GPU. Повтори позже.");
                throw new IOException("Команда Kaggle не выполнена. Проверь интернет, квоту и доступ к приватному заданию.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException("Команда Kaggle не ответила вовремя. Повтори, чтобы продолжить.");
            }
            finally
            {
                if (!process.HasExited)
                    try { process.Kill(); } catch (InvalidOperationException) { }
            }
        }

        private static string Quote(string value) =>
            "\"" + Regex.Replace(value, @"(\\*)(""|$)", match =>
                match.Groups[1].Value + match.Groups[1].Value
                + (match.Groups[2].Length > 0 ? "\\\"" : "")) + "\"";
    }
}
