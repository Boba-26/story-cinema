using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AlternativeHistory
{
    public sealed class MovieNarration
    {
        public byte[] WavBytes { get; }
        public float[] Samples { get; }
        public int SampleRate { get; }
        public int[] SceneStartSamples { get; }
        public string EngineName { get; }
        public string VoiceName { get; }
        public float DurationSeconds => Samples.Length / (float)SampleRate;

        internal MovieNarration(byte[] wavBytes, float[] samples, int sampleRate, int[] starts, string engine, string voice)
        {
            WavBytes = wavBytes;
            Samples = samples;
            SampleRate = sampleRate;
            SceneStartSamples = starts;
            EngineName = engine;
            VoiceName = voice;
        }
    }

    public sealed class MovieNarrator
    {
        private static readonly string[] AttemptFiles = { "narration.wav", "cuts.txt" };
        private readonly string modelsDirectory;

        public MovieNarrator(string modelsDirectory)
        {
            if (string.IsNullOrWhiteSpace(modelsDirectory))
                throw new ArgumentException("Укажите папку локальных моделей.", nameof(modelsDirectory));
            this.modelsDirectory = Path.GetFullPath(modelsDirectory);
        }

        public async Task<MovieNarration> GenerateAsync(IReadOnlyList<string> sceneTexts,
            CancellationToken token, Action<int, int> progress = null)
        {
            token.ThrowIfCancellationRequested();
            if (sceneTexts == null || sceneTexts.Count == 0)
                throw new ArgumentException("Для озвучивания нужен текст сцен.", nameof(sceneTexts));
            var texts = new string[sceneTexts.Count];
            for (int index = 0; index < texts.Length; index++)
            {
                if (string.IsNullOrWhiteSpace(sceneTexts[index]))
                    throw new ArgumentException($"Текст сцены № {index + 1} пуст.", nameof(sceneTexts));
                texts[index] = RussianSpeechText.Normalize(sceneTexts[index]);
            }

            var context = SynchronizationContext.Current;
            void Report(int completed)
            {
                if (progress == null || token.IsCancellationRequested) return;
                if (context == null) progress(completed, texts.Length);
                else context.Post(_ =>
                {
                    if (!token.IsCancellationRequested) progress(completed, texts.Length);
                }, null);
            }

            Backend[] backends = AvailableBackends().ToArray();
            if (backends.Length == 0)
                throw new IOException("В папке LocalModels отсутствуют готовые голосовые модели и Python.");

            return await Task.Run(async () =>
            {
                string work = Path.Combine(modelsDirectory, "work", "tts-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                try
                {
                    var utf8 = new UTF8Encoding(false);
                    File.WriteAllText(Path.Combine(work, "narrate.py"), Worker, utf8);
                    File.WriteAllLines(Path.Combine(work, "scenes.txt"), texts, utf8);

                    var failures = new List<string>();
                    foreach (Backend backend in backends)
                    {
                        token.ThrowIfCancellationRequested();
                        Report(0);
                        try
                        {
                            foreach (string file in AttemptFiles)
                                File.Delete(Path.Combine(work, file));
                            await RunBackend(backend, work, texts.Length, Report, token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            return ReadNarration(work, texts.Length, backend, token);
                        }
                        catch (Exception error) when (error is IOException || error is Win32Exception)
                        {
                            failures.Add($"{backend.DisplayName}: {error.Message}");
                        }
                    }
                    throw new IOException("Локальная озвучка не завершилась. " + string.Join(" ", failures));
                }
                finally
                {
                    foreach (string file in AttemptFiles.Concat(new[] { "narrate.py", "scenes.txt" }))
                        File.Delete(Path.Combine(work, file));
                    Directory.Delete(work);
                }
            }, token).ConfigureAwait(false);
        }

        private IEnumerable<Backend> AvailableBackends()
        {
            string chatterPython = Path.Combine(modelsDirectory, "chatterbox-env", "Scripts", "python.exe");
            string[] directories = { modelsDirectory };
            string[] search = directories.Select(path => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string silero = search.Select(directory => Path.Combine(directory, "v5_6_ru.pt")).FirstOrDefault(File.Exists);
            string[] piperPythons = search.Select(directory => Path.Combine(directory, "piper-env", "Scripts", "python.exe"))
                .Where(File.Exists).ToArray();
            if (silero != null)
            {
                if (File.Exists(chatterPython))
                    yield return new Backend("silero", "Silero v5.6", "Евгений", chatterPython, silero, true);

                foreach (string python in piperPythons.DefaultIfEmpty(chatterPython).Where(File.Exists))
                    yield return new Backend("silero", "Silero v5.6", "Евгений", python, silero, false);
            }

            string chatter = Path.Combine(modelsDirectory, "chatterbox-multilingual-v3");
            string[] chatterFiles = { "ve.pt", "t3_mtl23ls_v3.safetensors", "s3gen.pt",
                "grapheme_mtl_merged_expanded_v1.json", "conds.pt", "Cangjie5_TC.json" };
            if (File.Exists(chatterPython) && chatterFiles.All(file => File.Exists(Path.Combine(chatter, file))))
            {
                yield return new Backend("chatterbox", "Chatterbox Multilingual V3", "Встроенный голос", chatterPython, chatter, true);
                yield return new Backend("chatterbox", "Chatterbox Multilingual V3", "Встроенный голос", chatterPython, chatter, false);
            }

            foreach (string directory in search)
            {
                string python = Path.Combine(directory, "piper-env", "Scripts", "python.exe");
                string piper = Path.Combine(directory, "ru_RU-irina-medium.onnx");
                if (File.Exists(python) && File.Exists(piper) && File.Exists(piper + ".json"))
                    yield return new Backend("piper", "Piper", "Ирина", python, piper, false);
            }
        }

        private static async Task RunBackend(Backend backend, string work, int total, Action<int> progress,
            CancellationToken token)
        {
            var governor = ComputeGovernor.Shared;
            await governor.WaitForCapacityAsync(token).ConfigureAwait(false);
            int threads = Math.Max(1, governor.SuggestedCpuThreads);
            string threadCount = threads.ToString(CultureInfo.InvariantCulture);
            var start = new ProcessStartInfo
            {
                FileName = backend.Python,
                Arguments = "-B -u narrate.py " + backend.Id + " " + Quote(backend.Weights) + " " +
                    (backend.UsesGpu ? "cuda" : "cpu") + " " + threadCount,
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            start.EnvironmentVariables["HF_HUB_OFFLINE"] = "1";
            start.EnvironmentVariables["TRANSFORMERS_OFFLINE"] = "1";
            foreach (string variable in new[] { "OMP_NUM_THREADS", "MKL_NUM_THREADS", "OPENBLAS_NUM_THREADS", "NUMEXPR_NUM_THREADS" })
                start.EnvironmentVariables[variable] = threadCount;
            if (backend.Id == "chatterbox")
                start.EnvironmentVariables["PKUSEG_HOME"] = Path.Combine(Path.GetDirectoryName(backend.Weights), "pkuseg");
            start.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            using (var process = new Process { StartInfo = start })
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(30));
                token.ThrowIfCancellationRequested();
                var workerPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                process.OutputDataReceived += (_, item) =>
                {
                    if (item.Data == null) return;
                    const string processMarker = "PROCESS ";
                    if (item.Data.StartsWith(processMarker, StringComparison.Ordinal) &&
                        int.TryParse(item.Data.Substring(processMarker.Length), NumberStyles.None,
                            CultureInfo.InvariantCulture, out int workerId) && workerId > 0)
                    {
                        workerPid.TrySetResult(workerId);
                        return;
                    }
                    const string marker = "SCENE ";
                    if (item.Data.StartsWith(marker, StringComparison.Ordinal) &&
                        int.TryParse(item.Data.Substring(marker.Length), NumberStyles.None,
                            CultureInfo.InvariantCulture, out int completed) && completed > 0 && completed <= total)
                        progress(completed);
                };
                process.Start();
                process.BeginOutputReadLine();
                Task<string> errors = process.StandardError.ReadToEndAsync();
                IDisposable lease = null;
                Process worker = null;
                try
                {
                    while (!process.HasExited && !workerPid.Task.IsCompleted)
                        await Task.Delay(50, deadline.Token).ConfigureAwait(false);
                    if (!process.HasExited)
                    {
                        // Attach the actual interpreter, even when python.exe is only the venv launcher.
                        worker = Process.GetProcessById(workerPid.Task.Result);
                        lease = governor.Attach(worker, backend.UsesGpu);
                        process.StandardInput.WriteLine("ready");
                        process.StandardInput.Close();
                    }
                    while (!process.HasExited) await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    StopBackend(process);
                    process.WaitForExit();
                    token.ThrowIfCancellationRequested();
                    throw new IOException("Истекло время ожидания голосового движка.");
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        StopBackend(process);
                        process.WaitForExit();
                    }
                    lease?.Dispose();
                    worker?.Dispose();
                }
                process.WaitForExit();
                string diagnostic = (await errors.ConfigureAwait(false)).TrimEnd();
                if (process.ExitCode == 0) return;
                string errorType = diagnostic.Split('\n').LastOrDefault()?.Trim();
                if (!string.IsNullOrEmpty(errorType))
                    errorType = Regex.Match(errorType, @"^[A-Za-z0-9_.]+(?=:)").Value;
                throw new IOException(string.IsNullOrEmpty(errorType)
                    ? $"Движок завершился с кодом {process.ExitCode}."
                    : $"Движок завершился с ошибкой {errorType}.");
            }
        }

        private static void StopBackend(Process process)
        {
            if (process.HasExited) return;
            try
            {
                // Windows venv Python launches the base interpreter as a child process.
                string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                string taskkill = Path.Combine(system, "taskkill.exe");
                if (File.Exists(taskkill))
                {
                    using (Process terminator = Process.Start(new ProcessStartInfo
                    {
                        FileName = taskkill,
                        Arguments = "/PID " + process.Id.ToString(CultureInfo.InvariantCulture) + " /T /F",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }))
                    {
                        terminator?.WaitForExit(3000);
                    }
                }
                if (!process.HasExited) process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited) { }
        }

        private static MovieNarration ReadNarration(string work, int count, Backend backend, CancellationToken token)
        {
            string[] cutLines = File.ReadAllLines(Path.Combine(work, "cuts.txt"));
            if (cutLines.Length != count) throw new IOException("Число точек смены сцен не совпало с числом сцен.");
            var starts = new int[count];
            for (int index = 0; index < count; index++)
            {
                if (!int.TryParse(cutLines[index], NumberStyles.None, CultureInfo.InvariantCulture, out starts[index]))
                    throw new IOException("Движок вернул неверные точки смены сцен.");
            }

            byte[] wav = File.ReadAllBytes(Path.Combine(work, "narration.wav"));
            return Decode(wav, starts, backend.DisplayName, backend.Voice, token);
        }

        public static MovieNarration DecodeSaved(byte[] wav, int[] starts, string engine, string voice)
        {
            return Decode(wav, starts, engine, voice, CancellationToken.None);
        }

        private static MovieNarration Decode(byte[] wav, int[] starts, string engine, string voice, CancellationToken token)
        {
            const int headerSize = 44;
            if (wav == null || wav.Length <= headerSize || (wav.Length - headerSize) % 2 != 0 ||
                Encoding.ASCII.GetString(wav, 0, 4) != "RIFF" ||
                BitConverter.ToInt32(wav, 4) != wav.Length - 8 ||
                Encoding.ASCII.GetString(wav, 8, 8) != "WAVEfmt " ||
                BitConverter.ToInt32(wav, 16) != 16 || BitConverter.ToInt16(wav, 20) != 1 ||
                BitConverter.ToInt16(wav, 22) != 1 || BitConverter.ToInt16(wav, 34) != 16 ||
                Encoding.ASCII.GetString(wav, 36, 4) != "data" ||
                BitConverter.ToInt32(wav, 40) != wav.Length - headerSize)
                throw new IOException("Звуковая дорожка повреждена.");

            int sampleRate = BitConverter.ToInt32(wav, 24);
            if (sampleRate <= 0) throw new IOException("В дорожке отсутствует частота дискретизации.");
            int sampleCount = (wav.Length - headerSize) / 2;
            if (starts == null || starts.Length == 0) throw new IOException("Отсутствуют точки смены сцен.");
            for (int index = 0; index < starts.Length; index++)
            {
                if (starts[index] >= sampleCount || (index == 0 ? starts[index] != 0 : starts[index] <= starts[index - 1]))
                    throw new IOException("Неверные точки смены сцен.");
            }

            var samples = new float[sampleCount];
            for (int index = 0; index < sampleCount; index++)
            {
                if ((index & 65535) == 0) token.ThrowIfCancellationRequested();
                samples[index] = BitConverter.ToInt16(wav, headerSize + index * 2) / 32768f;
            }
            return new MovieNarration(wav, samples, sampleRate, starts, engine, voice);
        }

        private static string Quote(string value)
        {
            return "\"" + Regex.Replace(value, @"(\\*)(""|$)", match =>
                match.Groups[1].Value + match.Groups[1].Value +
                (match.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
        }

        private sealed class Backend
        {
            public readonly string Id;
            public readonly string Name;
            public readonly string Voice;
            public readonly string Python;
            public readonly string Weights;
            public readonly bool UsesGpu;
            public string DisplayName => Name + (UsesGpu ? " (GPU · CUDA)" : " (CPU)");

            public Backend(string id, string name, string voice, string python, string weights, bool usesGpu)
            {
                Id = id;
                Name = name;
                Voice = voice;
                Python = python;
                Weights = weights;
                UsesGpu = usesGpu;
            }
        }

        private const string Worker = @"
import os
import re
import sys
import wave
from pathlib import Path

engine, model_path, device, thread_count = sys.argv[1:]
thread_count = int(thread_count)
print(f'PROCESS {os.getpid()}', flush=True)
if sys.stdin.readline().strip() != 'ready':
    raise SystemExit(2)

import numpy as np

lines = Path('scenes.txt').read_text(encoding='utf-8').splitlines()

if engine == 'chatterbox':
    import torch
    from chatterbox.mtl_tts import ChatterboxMultilingualTTS

    torch.set_num_threads(thread_count)
    if device == 'cuda' and not torch.cuda.is_available():
        raise RuntimeError('CUDA is unavailable')
    voice = ChatterboxMultilingualTTS.from_local(model_path, device=device, t3_model='v3')
    sample_rate = voice.sr
    max_chars = 285

    def speak(text):
        samples = voice.generate(text, language_id='ru', exaggeration=0.52, cfg_weight=0.42, temperature=0.65)
        return samples.detach().cpu().numpy()

elif engine == 'silero':
    import torch

    torch.set_num_threads(thread_count)
    if device == 'cuda' and not torch.cuda.is_available():
        raise RuntimeError('CUDA is unavailable')
    voice = torch.package.PackageImporter(model_path).load_pickle('tts_models', 'model')
    voice.to(torch.device(device))
    sample_rate = 24000
    max_chars = 520

    def speak(text):
        samples = voice.apply_tts(text=text, speaker='eugene', sample_rate=sample_rate, put_accent=True, put_yo=True)
        return samples.detach().cpu().numpy()

elif engine == 'piper':
    import json
    import onnxruntime
    import piper
    from piper import PiperVoice
    from piper.config import PiperConfig

    espeak = Path(piper.__file__).parent / 'espeak-ng-data'
    options = onnxruntime.SessionOptions()
    options.intra_op_num_threads = thread_count
    options.inter_op_num_threads = 1
    config = PiperConfig.from_dict(json.loads(Path(model_path + '.json').read_text(encoding='utf-8')))
    voice = PiperVoice(
        config=config, espeak_data_dir=espeak,
        session=onnxruntime.InferenceSession(model_path, sess_options=options, providers=['CPUExecutionProvider']))
    sample_rate = voice.config.sample_rate
    max_chars = 520

    def speak(text):
        return np.concatenate([part.audio_float_array for part in voice.synthesize(text)])

else:
    raise ValueError('Unknown TTS engine')

def utterances(line):
    phrases = re.split(r'(?<=[.!?…])\s+', line)
    current = ''
    for phrase in phrases:
        if current and len(current) + len(phrase) + 1 > max_chars:
            yield current
            current = ''
        if len(phrase) <= max_chars:
            current = (current + ' ' + phrase).strip()
            continue
        for word in phrase.split():
            if current and len(current) + len(word) + 1 > max_chars:
                yield current
                current = ''
            current = (current + ' ' + word).strip()
    if current:
        yield current

def pcm(text):
    raw = np.asarray(speak(text), dtype=np.float32).reshape(-1)
    if raw.size < sample_rate // 10 or not np.isfinite(raw).all():
        raise ValueError('Invalid speech output')
    onset = np.flatnonzero(np.abs(raw) >= 0.0065)
    if onset.size == 0:
        raise ValueError('Silent speech output')
    # Keep quiet consonants around the detected speech, and trim only the ends.
    left = max(0, int(onset[0]) - round(sample_rate * 0.055))
    right = min(raw.size, int(onset[-1]) + round(sample_rate * 0.095))
    raw = raw[left:right].copy()
    fade = min(round(sample_rate * 0.007), raw.size // 2)
    if fade > 1:
        gain = np.linspace(0, 1, fade, dtype=np.float32)
        raw[:fade] *= gain
        raw[-fade:] *= gain[::-1]
    return (np.clip(raw, -1.0, 1.0) * 32767).astype('<i2').tobytes()

offset = 0
starts = []
with wave.open('narration.wav', 'wb') as audio:
    audio.setparams((1, 2, sample_rate, 0, 'NONE', ''))
    for index, line in enumerate(lines):
        if index:
            pause = round(sample_rate * 0.16)
            audio.writeframesraw(bytes(pause * 2))
            offset += pause
        starts.append(offset)
        for part_index, part in enumerate(utterances(line)):
            if part_index:
                pause = round(sample_rate * 0.12)
                audio.writeframesraw(bytes(pause * 2))
                offset += pause
            speech = pcm(part)
            audio.writeframesraw(speech)
            offset += len(speech) // 2
        print(f'SCENE {index + 1}', flush=True)

Path('cuts.txt').write_text('\n'.join(str(start) for start in starts), encoding='ascii')
";
    }
}
