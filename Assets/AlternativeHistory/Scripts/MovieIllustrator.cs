using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace AlternativeHistory
{
    public sealed class MovieIllustrator
    {
        private const long MaxPngBytes = 32 * 1024 * 1024;
        private const string LightningModel = "sdxl_lightning_4step.q4_0.gguf";
        private const string TurboModel = "sd_turbo_q4_0.gguf";
        private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private static readonly uint[] PngCrc = MakeCrcTable();
        private static readonly Regex SamplingStep = new Regex(@"\b(\d+)\s*/\s*([48])\s*[-|]");

        private readonly string directory;
        private readonly List<Renderer> renderers = new List<Renderer>();
        private readonly SemaphoreSlim renderGate = new SemaphoreSlim(1, 1);
        private int preferredRenderer;

        [Serializable]
        private sealed class ModelConfig
        {
            public string imageExe;
            public string checkpoint;
            public bool lightning;
        }

        private sealed class Renderer
        {
            public readonly string Exe;
            public readonly string Checkpoint;
            public readonly bool Lightning;
            public readonly bool CpuVae;
            public readonly string Encoder;
            public readonly string Autoencoder;
            public readonly int Width;
            public readonly int Height;
            public bool ZImage => Encoder != null;
            public bool UsesGpu => ZImage || string.Equals(Path.GetFileName(Path.GetDirectoryName(Exe)),
                "sd-vulkan", StringComparison.OrdinalIgnoreCase);
            public string Name => (ZImage
                ? (Checkpoint.EndsWith("Q3_K_S.gguf", StringComparison.OrdinalIgnoreCase) ? "Z-Image-Turbo Q3" : "Z-Image-Turbo Q4")
                : Lightning ? "SDXL Lightning (резерв)" : "SD Turbo (резерв)") + (UsesGpu ? " · Vulkan" : " · CPU");

            public Renderer(string exe, string checkpoint, bool lightning, bool cpuVae)
            {
                Exe = exe;
                Checkpoint = checkpoint;
                Lightning = lightning;
                CpuVae = cpuVae;
                Width = lightning ? 768 : 512;
                Height = lightning ? 448 : 320;
            }

            public Renderer(string exe, string checkpoint, string encoder, string autoencoder, bool cpuVae,
                int width, int height)
            {
                Exe = exe;
                Checkpoint = checkpoint;
                Encoder = encoder;
                Autoencoder = autoencoder;
                CpuVae = cpuVae;
                Width = width;
                Height = height;
            }
        }

        public MovieIllustrator(string modelsDirectory)
        {
            if (string.IsNullOrWhiteSpace(modelsDirectory))
                throw new ArgumentException("Укажите каталог локальных моделей.", nameof(modelsDirectory));

            directory = Path.GetFullPath(modelsDirectory);
            string vulkan = Path.Combine(directory, "sd-vulkan", "sd-cli.exe");
            AddZImage(vulkan, Path.Combine(directory, "z-image"));

            string configPath = Path.Combine(directory, "models.json");
            if (File.Exists(configPath))
            {
                ModelConfig config = JsonUtility.FromJson<ModelConfig>(File.ReadAllText(configPath));
                if (config != null)
                    AddRenderer(Resolve(directory, config.imageExe), Resolve(directory, config.checkpoint), config.lightning);
            }

            string cpu = Path.Combine(directory, "sd-cpu", "sd-cli.exe");
            AddRenderer(vulkan, Path.Combine(directory, LightningModel), true);
            AddRenderer(vulkan, Path.Combine(directory, TurboModel), false);
            AddRenderer(cpu, Path.Combine(directory, TurboModel), false);
            AddRenderer(cpu, Path.Combine(directory, LightningModel), true);
        }

        public bool IsAvailable => renderers.Count > 0;
        public string PreferredModelName => IsAvailable ? renderers[preferredRenderer].Name : null;
        public string LastModelName { get; private set; }

        public static string RemoveTextRequests(string value)
        {
            string cleaned = Regex.Replace(value, "[\"«“][^\"»”\\r\\n]{1,140}[\"»”]", "");
            return Regex.Replace(cleaned,
                @"(?i)\b(?:lettering|captions?|subtitles?|labels?|logos?|watermarks?|inscriptions?|typography|text overlays?|slogans?|надпис\p{L}*|слоган\p{L}*|субтитр\p{L}*|логотип\p{L}*|вывеск\p{L}*|типографик\p{L}*)\b",
                "").Trim();
        }

        public static string BuildPrompt(string englishPrompt, string artDirection = null)
        {
            if (string.IsNullOrWhiteSpace(englishPrompt))
                throw new ArgumentException("Нужно английское описание действия, места и эпохи.", nameof(englishPrompt));
            string scene = Regex.Replace(RemoveTextRequests(englishPrompt), @"\s+", " ");
            if (scene.Length == 0) scene = "Figures and objects in a historically plausible setting";
            const string textFree = "All visible surfaces are blank and unmarked. Documents face away. No writing or character-like marks anywhere. ";
            if (scene.Length > 1800)
                throw new ArgumentException("Сократите английское описание кадра до 1800 символов.", nameof(englishPrompt));

            if (!string.IsNullOrWhiteSpace(artDirection))
                return textFree + scene.TrimEnd('.') + ". Wide 16:9 historical storyboard. " + artDirection
                    + " Text-free artwork with blank paper and signs, no letters, digits, captions or inscriptions.";

            return textFree + scene.TrimEnd('.') + ". Wide historical storyboard in muted sepia and charcoal on warm ivory paper. "
                + "Clean dark ink contours, clearly separated silhouettes, simple background and open space, "
                + "sparse graphite hatching confined to shadows, period-accurate costumes and architecture, "
                + "one focused action, no lettering or watermarks.";
        }

        public async Task<byte[]> GenerateAsync(
            string englishPrompt, CancellationToken token, IProgress<float> progress = null, TimeSpan? timeout = null,
            string artDirection = null)
        {
            if (!IsAvailable)
                throw new FileNotFoundException("В LocalModels не найдены sd-cli.exe и совместимые веса Stable Diffusion.", directory);
            string prompt = BuildPrompt(englishPrompt, artDirection);
            TimeSpan limit = timeout ?? TimeSpan.FromMinutes(10);
            if (limit <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));

            await ComputeGovernor.Shared.WaitForCapacityAsync(token).ConfigureAwait(false);
            string work = Path.Combine(directory, "work");
            string temp = Path.GetFullPath(Path.Combine(work, "frame-" + Guid.NewGuid().ToString("N")));
            bool created = false;
            await renderGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                LastModelName = null;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    deadline.CancelAfter(limit);
                    Directory.CreateDirectory(temp);
                    created = true;
                    var state = new FrameProgress(progress);
                    state.Report();
                    int start = preferredRenderer;
                    Exception last = null;
                    for (int attempt = 0; attempt < renderers.Count; attempt++)
                    {
                        int index = (start + attempt) % renderers.Count;
                        Renderer renderer = renderers[index];
                        string output = Path.Combine(temp, "frame-" + attempt + ".png");
                        using var attemptBudget = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                        int minutes = renderer.ZImage ? 5 : 3;
                        attemptBudget.CancelAfter(TimeSpan.FromMinutes(minutes));
                        try
                        {
                            await Render(renderer, prompt, output, state, attemptBudget.Token).ConfigureAwait(false);
                            deadline.Token.ThrowIfCancellationRequested();
                            byte[] png = ReadPng(output, renderer.Width, renderer.Height);
                            if (await HasVisibleTextAsync(output, attemptBudget.Token).ConfigureAwait(false))
                                throw new IOException("OCR обнаружил надпись на кадре. Требуется перерисовка.");
                            deadline.Token.ThrowIfCancellationRequested();
                            preferredRenderer = index;
                            LastModelName = renderer.Name;
                            state.Advance(100);
                            state.Report();
                            return png;
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            if (deadline.IsCancellationRequested)
                                throw new TimeoutException("Генерация кадра превысила общий лимит времени.");
                            last = new TimeoutException($"{renderer.Name} не успел создать кадр за {minutes} мин.");
                        }
                        catch (Exception error) when (error is IOException || error is System.ComponentModel.Win32Exception)
                        {
                            last = error;
                        }
                    }

                    throw new IOException("Локальная модель не создала кадр. " + last?.Message, last);
                }
            }
            finally
            {
                try
                {
                    if (created && string.Equals(Path.GetDirectoryName(temp), work, StringComparison.OrdinalIgnoreCase))
                        Directory.Delete(temp, true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                finally { renderGate.Release(); }
            }
        }

        private static string Resolve(string root, string path)
        {
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(Path.Combine(root, path));
        }

        private void AddZImage(string exe, string modelRoot)
        {
            string encoder = Path.Combine(modelRoot, "Qwen3-4B-Q4_K_M.gguf");
            string autoencoder = Path.Combine(modelRoot, "ae.safetensors");
            if (!File.Exists(exe) || !File.Exists(encoder) || !File.Exists(autoencoder)) return;
            string model = Path.Combine(modelRoot, "z-image-turbo-Q3_K_S.gguf");
            if (!File.Exists(model)) return;
            renderers.Add(new Renderer(exe, model, encoder, autoencoder, false, 768, 432));
            renderers.Add(new Renderer(exe, model, encoder, autoencoder, false, 512, 288));
            renderers.Add(new Renderer(exe, model, encoder, autoencoder, true, 512, 288));
        }

        private void AddRenderer(string exe, string checkpoint, bool lightning)
        {
            if (!File.Exists(exe) || !File.Exists(checkpoint)) return;
            if (renderers.Exists(renderer => renderer.Exe == exe && renderer.Checkpoint == checkpoint)) return;
            renderers.Add(new Renderer(exe, checkpoint, lightning, false));
            if (lightning && Path.GetFileName(Path.GetDirectoryName(exe)) == "sd-vulkan")
                renderers.Add(new Renderer(exe, checkpoint, true, true));
        }

        private static async Task<bool> HasVisibleTextAsync(string image, CancellationToken token)
        {
            string engine = Environment.GetEnvironmentVariable("ALT_HISTORY_TESSERACT") ?? "tesseract.exe";
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = engine, Arguments = Quote(image) + " stdout --psm 11 tsv",
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                }
            };
            try { process.Start(); }
            catch (System.ComponentModel.Win32Exception) { return false; }
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                while (!process.HasExited) await Task.Delay(100, token).ConfigureAwait(false);
                string table = await stdout.ConfigureAwait(false);
                await stderr.ConfigureAwait(false);
                if (process.ExitCode != 0) return false;
                foreach (string row in table.Split('\n'))
                {
                    string[] fields = row.TrimEnd('\r').Split('\t');
                    if (fields.Length != 12 || !float.TryParse(fields[10], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out float strength) || strength < 72) continue;
                    if (fields[11].Count(char.IsLetterOrDigit) >= 3) return true;
                }
                return false;
            }
            finally
            {
                if (!process.HasExited) process.Kill();
            }
        }

        private async Task Render(Renderer renderer, string prompt, string output, FrameProgress progress, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var args = new List<string>
            {
                "-p", prompt,
                "-W", renderer.Width.ToString(CultureInfo.InvariantCulture),
                "-H", renderer.Height.ToString(CultureInfo.InvariantCulture),
                "--threads", ComputeGovernor.Shared.SuggestedCpuThreads.ToString(CultureInfo.InvariantCulture),
                "--cfg-scale", "1", "-s", "-1", "-o", output,
            };
            if (renderer.ZImage)
            {
                args.AddRange(new[]
                {
                    "--diffusion-model", renderer.Checkpoint, "--llm", renderer.Encoder, "--vae", renderer.Autoencoder,
                    "--steps", "8", "--mmap", "--backend",
                    renderer.CpuVae ? "diffusion=vulkan0,te=vulkan0,vae=cpu" : "diffusion=vulkan0,te=vulkan0,vae=vulkan0",
                    "--flash-attn", "off,diffusion=on", "--max-vram", "vulkan0=4.2",
                });
                if (renderer.Width > 512)
                    args.AddRange(new[] { "--vae-tiling", "--vae-tile-size", "512" });
                else if (renderer.CpuVae)
                    args.Add("--vae-tiling");
            }
            else
            {
                args.AddRange(new[] { "-m", renderer.Checkpoint, "--steps", "4",
                    "--sampling-method", renderer.Lightning ? "euler" : "euler_a" });
                if (renderer.Lightning) args.AddRange(new[] { "--scheduler", "sgm_uniform", "--vae-tiling" });
                if (renderer.CpuVae) args.AddRange(new[] { "--backend", "vae=cpu" });
            }

            var logs = new Queue<string>();
            using (var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = renderer.Exe,
                    Arguments = string.Join(" ", args.ConvertAll(Quote)),
                    WorkingDirectory = Path.GetDirectoryName(output),
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            })
            {
                process.StartInfo.EnvironmentVariables["TEMP"] = process.StartInfo.WorkingDirectory;
                process.StartInfo.EnvironmentVariables["TMP"] = process.StartInfo.WorkingDirectory;
                DataReceivedEventHandler read = (_, message) =>
                {
                    if (string.IsNullOrWhiteSpace(message.Data)) return;
                    progress.Observe(message.Data);
                    lock (logs)
                    {
                        if (logs.Count == 8) logs.Dequeue();
                        logs.Enqueue(message.Data);
                    }
                };
                process.OutputDataReceived += read;
                process.ErrorDataReceived += read;
                if (!process.Start()) throw new IOException("Не удалось запустить sd-cli.");
                using var allocation = ComputeGovernor.Shared.Attach(process, renderer.UsesGpu);
                try
                {
                    progress.Advance(8);
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    while (!process.HasExited)
                    {
                        progress.Report();
                        await Task.Delay(100, token).ConfigureAwait(false);
                    }
                    await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (process.ExitCode != 0)
                    {
                        string details;
                        lock (logs) details = string.Join(" ", logs);
                        if (details.Length > 480) details = details.Substring(details.Length - 480);
                        throw new IOException($"sd-cli завершился с кодом {process.ExitCode}. {details}");
                    }
                    progress.Advance(96);
                    progress.Report();
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) when (process.HasExited) { }
                        await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
                    }
                }
            }
        }

        private sealed class FrameProgress
        {
            private readonly IProgress<float> callback;
            private int step;
            private int reported = -1;

            public FrameProgress(IProgress<float> callback)
            {
                this.callback = callback;
            }

            public void Observe(string message)
            {
                if (message.IndexOf("sampling started", StringComparison.OrdinalIgnoreCase) >= 0)
                    Advance(34);
                Match match = SamplingStep.Match(message);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int index)
                    && int.TryParse(match.Groups[2].Value, out int steps) && index >= 0 && index <= steps)
                    Advance(34 + index * 40 / steps);
                if (message.IndexOf("sampling completed", StringComparison.OrdinalIgnoreCase) >= 0)
                    Advance(78);
                if (message.IndexOf("decode graph completed", StringComparison.OrdinalIgnoreCase) >= 0)
                    Advance(91);
            }

            public void Advance(int value)
            {
                int current = Volatile.Read(ref step);
                while (value > current)
                {
                    int prior = Interlocked.CompareExchange(ref step, value, current);
                    if (prior == current) return;
                    current = prior;
                }
            }

            public void Report()
            {
                int value = Volatile.Read(ref step);
                if (value == reported) return;
                reported = value;
                callback?.Report(value / 100f);
            }
        }

        private static string Quote(string value)
        {
            return "\"" + Regex.Replace(value, @"(\\*)(""|$)", match =>
                match.Groups[1].Value + match.Groups[1].Value
                + (match.Groups[2].Length > 0 ? "\\\"" : "")) + "\"";
        }

        private static byte[] ReadPng(string path, int width, int height)
        {
            if (!File.Exists(path))
                throw new IOException("Stable Diffusion не записала файл кадра.");
            long length = new FileInfo(path).Length;
            if (length < 57 || length > MaxPngBytes)
                throw new IOException("Размер PNG вне допустимого диапазона.");
            byte[] data = File.ReadAllBytes(path);
            if (!ValidPng(data, width, height))
                throw new IOException("Кадр PNG неполный, повреждён или имеет неожиданный размер.");
            return data;
        }

        private static bool ValidPng(byte[] data, int width, int height)
        {
            if (data.Length < 57) return false;
            for (int i = 0; i < PngSignature.Length; i++)
                if (data[i] != PngSignature[i]) return false;

            int position = PngSignature.Length;
            bool header = false, image = false;
            while (position <= data.Length - 12)
            {
                uint size = ReadBigEndian(data, position);
                if (size > data.Length - position - 12) return false;
                int end = position + 8 + (int)size;
                uint crc = uint.MaxValue;
                for (int i = position + 4; i < end; i++)
                    crc = PngCrc[(crc ^ data[i]) & 255] ^ (crc >> 8);
                if (~crc != ReadBigEndian(data, end)) return false;

                uint type = ReadBigEndian(data, position + 4);
                if (!header)
                {
                    if (type != 0x49484452 || size != 13
                        || ReadBigEndian(data, position + 8) != width || ReadBigEndian(data, position + 12) != height)
                        return false;
                    header = true;
                }
                else if (type == 0x49444154 && size > 0) image = true;
                else if (type == 0x49454E44) return image && size == 0 && end == data.Length - 4;
                position = end + 4;
            }
            return false;
        }

        private static uint ReadBigEndian(byte[] data, int offset)
        {
            return (uint)data[offset] << 24 | (uint)data[offset + 1] << 16 | (uint)data[offset + 2] << 8 | data[offset + 3];
        }

        private static uint[] MakeCrcTable()
        {
            var table = new uint[256];
            for (uint index = 0; index < table.Length; index++)
            {
                uint value = index;
                for (int bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
                table[index] = value;
            }
            return table;
        }
    }
}
