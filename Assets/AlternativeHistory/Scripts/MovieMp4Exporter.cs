using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AlternativeHistory
{
    internal static class MovieMp4Exporter
    {
        private static string ResolveExe()
        {
            string configured = Environment.GetEnvironmentVariable("ALT_HISTORY_FFMPEG");
            if (!string.IsNullOrWhiteSpace(configured)) return configured;
            string bundled = Path.Combine(ProjectPaths.Root, "Tools", "FFmpeg", "bin", "ffmpeg.exe");
            return File.Exists(bundled) ? bundled : "ffmpeg.exe";
        }

        public static async Task ExportAsync(string target, string narration, string[] frames,
            int[] starts, int sampleCount, int sampleRate, string[][] captions, CancellationToken token)
        {
            if (frames.Length == 0 || frames.Length != starts.Length || sampleRate <= 0 ||
                starts[0] != 0 || sampleCount <= starts[starts.Length - 1])
                throw new IOException("Таймкоды фильма повреждены.");
            if (!File.Exists(narration))
                throw new IOException("Дикторская дорожка отсутствует.");
            if (captions == null || captions.Length != starts.Length)
                throw new IOException("Субтитры не соответствуют кадрам фильма.");

            var concat = new StringBuilder("ffconcat version 1.0\n");
            for (int i = 0; i < frames.Length; i++)
            {
                if (!File.Exists(frames[i])) throw new IOException($"Отсутствует кадр {i + 1}.");
                int end = i + 1 < starts.Length ? starts[i + 1] : sampleCount;
                if (end <= starts[i]) throw new IOException("Таймкоды фильма повреждены.");
                AppendFrame(concat, frames[i]);
                concat.Append("duration ").Append(Seconds(end - starts[i], sampleRate)).Append('\n');
            }
            // Repeat the last still so the concat demuxer can apply its duration.
            AppendFrame(concat, frames[frames.Length - 1]);
            string subtitles = BuildSubtitles(captions, starts, sampleCount, sampleRate);

            var governor = ComputeGovernor.Shared;
            await governor.WaitForCapacityAsync(token);
            token.ThrowIfCancellationRequested();
            string id = Guid.NewGuid().ToString("N");
            string inputDirectory = Path.GetDirectoryName(Path.GetFullPath(narration));
            string manifest = Path.Combine(inputDirectory, ".export-" + id + ".ffconcat");
            string subtitleName = ".export-" + id + ".srt";
            string subtitlePath = Path.Combine(inputDirectory, subtitleName);
            string temporary = Path.Combine(Path.GetDirectoryName(target), ".export-" + id + ".mp4");
            try
            {
                File.WriteAllText(manifest, concat.ToString(), new UTF8Encoding(false));
                File.WriteAllText(subtitlePath, subtitles, new UTF8Encoding(false));
                string threads = governor.SuggestedCpuThreads.ToString(CultureInfo.InvariantCulture);
                string videoFilter = "scale=1280:720:force_original_aspect_ratio=decrease,"
                    + "pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30,subtitles=filename=" + subtitleName
                    + ":charenc=UTF-8:force_style='FontName=Arial,FontSize=17,Outline=1,Shadow=0,BorderStyle=3,Alignment=2,MarginV=17'";
                var start = new ProcessStartInfo
                {
                    FileName = ResolveExe(),
                    WorkingDirectory = inputDirectory,
                    Arguments = "-nostdin -hide_banner -loglevel error -n -f concat -safe 0 -i " + Quote(manifest)
                        + " -i " + Quote(narration)
                        + " -map 0:v:0 -map 1:a:0 -t " + Seconds(sampleCount, sampleRate)
                        + " -filter_threads " + threads + " -vf "
                        + Quote(videoFilter)
                        + " -c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -threads " + threads
                        + " -c:a aac -b:a 160k -movflags +faststart " + Quote(temporary),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                };
                using var process = new Process { StartInfo = start };
                try { process.Start(); }
                catch (System.ComponentModel.Win32Exception error)
                {
                    throw new IOException("FFmpeg не найден. Проверь установку в папке Tools/FFmpeg.", error);
                }
                using var limit = governor.Attach(process, false);
                Task<string> errors = process.StandardError.ReadToEndAsync();
                try
                {
                    while (!process.HasExited) await Task.Delay(150, token);
                    token.ThrowIfCancellationRequested();
                    string message = (await errors).Trim();
                    if (process.ExitCode != 0 || !File.Exists(temporary))
                        throw new IOException("FFmpeg не смог сохранить фильм. " + message);
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        await errors;
                    }
                }

                token.ThrowIfCancellationRequested();
                if (File.Exists(target)) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
            }
            finally
            {
                File.Delete(manifest);
                File.Delete(subtitlePath);
                File.Delete(temporary);
            }
        }

        private static string BuildSubtitles(string[][] captions, int[] starts, int sampleCount, int sampleRate)
        {
            var result = new StringBuilder();
            int cue = 1;
            for (int scene = 0; scene < captions.Length; scene++)
            {
                var lines = captions[scene] ?? Array.Empty<string>();
                int characters = 0;
                foreach (string line in lines) characters += line?.Length ?? 0;
                if (characters == 0) continue;

                int start = starts[scene];
                int end = scene + 1 < starts.Length ? starts[scene + 1] : sampleCount;
                int consumed = 0;
                foreach (string line in lines)
                {
                    if (string.IsNullOrEmpty(line)) continue;
                    long from = SubtitleMilliseconds(start, end, consumed, characters, sampleRate);
                    consumed += line.Length;
                    long to = SubtitleMilliseconds(start, end, consumed, characters, sampleRate);
                    if (to <= from) continue;
                    result.Append(cue++).Append('\n')
                        .Append(SubtitleTimestamp(from)).Append(" --> ").Append(SubtitleTimestamp(to)).Append('\n')
                        .Append(EscapeSubtitle(line)).Append("\n\n");
                }
            }
            if (cue == 1) throw new IOException("В фильме нет текста для субтитров.");
            return result.ToString();
        }

        private static long SubtitleMilliseconds(int start, int end, int offset, int characters, int sampleRate) =>
            (long)Math.Round((start + (end - (double)start) * offset / characters) * 1000 / sampleRate);

        private static string SubtitleTimestamp(long milliseconds) => string.Format(CultureInfo.InvariantCulture,
            "{0:00}:{1:00}:{2:00},{3:000}", milliseconds / 3600000, milliseconds / 60000 % 60,
            milliseconds / 1000 % 60, milliseconds % 1000);

        private static string EscapeSubtitle(string line) =>
            line.Replace("\r", " ").Replace("\n", " ").Replace('\\', '＼').Replace('{', '｛').Replace('}', '｝')
                .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        private static void AppendFrame(StringBuilder concat, string path)
        {
            concat.Append("file '").Append(Path.GetFullPath(path).Replace('\\', '/').Replace("'", "'\\''"))
                .Append("'\noption framerate 1000\n");
        }

        private static string Seconds(int samples, int sampleRate) =>
            (samples / (double)sampleRate).ToString("0.000000000", CultureInfo.InvariantCulture);

        private static string Quote(string value) =>
            "\"" + Regex.Replace(value, @"(\\*)(""|$)", match =>
                match.Groups[1].Value + match.Groups[1].Value
                + (match.Groups[2].Length > 0 ? "\\\"" : "")) + "\"";

        public static string ChooseFile(string initialDirectory)
        {
            const int capacity = 32768;
            IntPtr buffer = Marshal.AllocHGlobal(capacity * sizeof(char));
            IntPtr filter = Marshal.StringToHGlobalUni("Видео MP4 (*.mp4)\0*.mp4\0\0");
            try
            {
                char[] name = "История.mp4\0".ToCharArray();
                Marshal.Copy(name, 0, buffer, name.Length);
                var dialog = new OpenFileName
                {
                    size = Marshal.SizeOf<OpenFileName>(),
                    owner = GetActiveWindow(),
                    filter = filter,
                    filterIndex = 1,
                    file = buffer,
                    maxFile = capacity,
                    initialDirectory = initialDirectory,
                    title = "Сохранить фильм",
                    // Explorer, existing directory, unchanged working directory, overwrite confirmation.
                    flags = 0x0008080E,
                    defaultExtension = "mp4",
                };
                if (!GetSaveFileName(ref dialog))
                {
                    if (CommDlgExtendedError() != 0)
                        throw new IOException("Не удалось открыть окно сохранения файла.");
                    return null;
                }
                string target = Marshal.PtrToStringUni(buffer);
                if (!string.Equals(Path.GetExtension(target), ".mp4", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Укажи имя файла с расширением .mp4.");
                return Path.GetFullPath(target);
            }
            finally
            {
                Marshal.FreeHGlobal(filter);
                Marshal.FreeHGlobal(buffer);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileName
        {
            public int size;
            public IntPtr owner;
            private IntPtr instance;
            public IntPtr filter;
            private IntPtr customFilter;
            private int maxCustomFilter;
            public int filterIndex;
            public IntPtr file;
            public int maxFile;
            private IntPtr fileTitle;
            private int maxFileTitle;
            [MarshalAs(UnmanagedType.LPWStr)] public string initialDirectory;
            [MarshalAs(UnmanagedType.LPWStr)] public string title;
            public int flags;
            private short fileOffset;
            private short fileExtension;
            [MarshalAs(UnmanagedType.LPWStr)] public string defaultExtension;
            private IntPtr customData;
            private IntPtr hook;
            private IntPtr templateName;
            private IntPtr reserved;
            private int reservedFlags;
            private int extendedFlags;
        }

        [DllImport("comdlg32.dll", EntryPoint = "GetSaveFileNameW", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSaveFileName(ref OpenFileName dialog);

        [DllImport("comdlg32.dll")]
        private static extern uint CommDlgExtendedError();

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();
    }
}
