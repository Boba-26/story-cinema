using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace AlternativeHistory
{
    public sealed class MovieTheater
    {
        private const string VoiceProfile = "silero-complete-sentences-180-v4";
        private const int MinimumFilmSeconds = 150;
        private const int MaximumFilmSeconds = 210;
        private const int TargetNarrationCharacters = 3650;
        private const string VisualProfile = "kaggle-no-text-v3";
        private const string LocalVisualProfile = "ink-no-text-v2";
        private readonly VisualElement root;
        private readonly VisualElement shell;
        private readonly AudioSource audio;
        private readonly string models;
        private readonly string library;
        private CancellationTokenSource preparation;
        private CancellationTokenSource exportWork;
        private VisualElement overlay;
        private VisualElement stage;
        private VisualElement footer;
        private Label status;
        private ProgressBar progress;
        private Button back;
        private Button play;
        private Slider seek;
        private Label time;
        private Label subtitles;
        private Image frame;
        private Image previousFrame;
        private Texture2D texture;
        private Texture2D previousTexture;
        private AudioClip clip;
        private MoviePlan plan;
        private MovieNarration speech;
        private string folder;
        private string frameFolder;
        private bool playing;
        private bool completed;
        private bool restoreScreenMode;
        private FullScreenMode previousScreenMode;
        private int currentShot = -1;
        private string[] subtitleLines;
        private float transitionStarted;

        [Serializable]
        private sealed class Tape
        {
            public int[] starts;
            public string engine;
            public string voice;
            public string profile;
        }

        public MovieTheater(VisualElement root, AudioSource audio, string dataDirectory, string models)
        {
            this.root = root;
            this.audio = audio;
            this.models = models;
            shell = root.Q(className: "story-shell");
            library = Path.Combine(Path.GetFullPath(dataDirectory), "Films");
            var styles = Resources.Load<StyleSheet>("AlternativeHistory/MovieStyles");
            if (styles != null && !root.styleSheets.Contains(styles)) root.styleSheets.Add(styles);
        }

        public bool HasFilm(StoryProject project, StoryRevision revision)
        {
            string path = FilmFolder(project, revision);
            string frames = FrameFolder(path, project, revision);
            return File.Exists(Path.Combine(path, "audio.json")) && File.Exists(Path.Combine(path, "story.wav"))
                && File.Exists(Path.Combine(path, "shots.json"))
                && revision.events.All(item => File.Exists(FramePath(frames, item.number)));
        }

        public bool HasPreviousFrames(StoryProject project, StoryRevision revision)
        {
            string path = FilmFolder(project, revision);
            return File.Exists(Path.Combine(path, "story.wav"))
                && (File.Exists(FramePath(path, 1))
                    || File.Exists(FramePath(Path.Combine(path, "ink-sharp-v2"), 1))
                    || File.Exists(FramePath(Path.Combine(path, "kaggle-color-v1"), 1))
                    || Directory.EnumerateDirectories(path, "kaggle-color-v2*")
                        .Concat(Directory.EnumerateDirectories(path, "ink-color-v1*"))
                        .Any(directory => File.Exists(FramePath(directory, 1)))
                    || Directory.EnumerateDirectories(path, VisualProfile + "*")
                        .Any(directory => File.Exists(FramePath(directory, 1)))
                    || Directory.EnumerateDirectories(path, LocalVisualProfile + "*")
                        .Any(directory => File.Exists(FramePath(directory, 1))));
        }

        public async void Open(StoryProject project, StoryRevision revision, Action finished, Action<string> failure)
        {
            if (preparation != null)
            {
                failure("Завершается предыдущая подготовка фильма. Повтори попытку через несколько секунд.");
                return;
            }
            Close();
            ShowOverlay(project.premise);
            back.text = "Отменить";
            var work = new CancellationTokenSource();
            preparation = work;
            var token = work.Token;
            try
            {
                folder = FilmFolder(project, revision);
                frameFolder = FrameFolder(folder, project, revision);
                Directory.CreateDirectory(frameFolder);
                string planPath = Path.Combine(folder, "shots.json");
                string visualPlanPath = Path.Combine(frameFolder, "shots.json");
                plan = ReadPlan(planPath);
                if (plan == null)
                {
                    SetProgress("Готовлю связный текст и описания кадров…", 0);
                    plan = await OllamaClient.PrepareMovieAsync(project, revision, token);
                    token.ThrowIfCancellationRequested();
                    byte[] data = Encoding.UTF8.GetBytes(JsonUtility.ToJson(plan, true));
                    Save(planPath, data);
                    Save(visualPlanPath, data);
                }
                else
                {
                    var visuals = ReadPlan(visualPlanPath);
                    if (visuals == null)
                    {
                        SetProgress("Готовлю описания цветных кадров…", 0);
                        visuals = await OllamaClient.PrepareMovieAsync(project, revision, token);
                        token.ThrowIfCancellationRequested();
                        Save(visualPlanPath, Encoding.UTF8.GetBytes(JsonUtility.ToJson(visuals, true)));
                    }
                    for (int index = 0; index < plan.shots.Length; index++)
                        plan.shots[index].image = visuals.shots[index].image;
                }

                string wavePath = Path.Combine(folder, "story.wav");
                string timingPath = Path.Combine(folder, "audio.json");
                if (File.Exists(wavePath) && File.Exists(timingPath))
                {
                    try
                    {
                        var timing = JsonUtility.FromJson<Tape>(File.ReadAllText(timingPath));
                        if (timing?.profile == VoiceProfile && timing.starts?.Length == plan.shots.Length)
                        {
                            speech = MovieNarrator.DecodeSaved(File.ReadAllBytes(wavePath), timing.starts,
                                timing.engine, timing.voice);
                        }
                    }
                    catch (Exception error) when (error is ArgumentException || error is IOException)
                    {
                        speech = null;
                    }
                }
                if (speech == null)
                {
                    speech = await PrepareNarrationAsync(project, revision, token);
                    token.ThrowIfCancellationRequested();
                    Save(planPath, Encoding.UTF8.GetBytes(JsonUtility.ToJson(plan, true)));
                    Save(wavePath, speech.WavBytes);
                    Save(timingPath, Encoding.UTF8.GetBytes(JsonUtility.ToJson(new Tape
                    {
                        starts = speech.SceneStartSamples, engine = speech.EngineName, voice = speech.VoiceName,
                        profile = VoiceProfile
                    }, true)));
                }

                if (plan.shots.Any(shot => !File.Exists(FramePath(frameFolder, shot.number))))
                {
                    IProgress<(string message, float value)> monitor = new Progress<(string message, float value)>(update =>
                    {
                        if (!token.IsCancellationRequested)
                            SetProgress(update.message, 40f + 60f * Mathf.Clamp01(update.value / 100f));
                    });
                    if (UsesLocalFrames(project))
                        await GenerateLocalFrames(project.visualStyle, monitor, token);
                    else
                    {
                        SetProgress("Отправляю описания кадров в приватное задание Kaggle…", 40);
                        var worker = Resources.Load<TextAsset>("AlternativeHistory/KaggleWorker");
                        if (worker == null)
                            throw new IOException("В сборке отсутствует сценарий генерации Kaggle.");
                        await KaggleMovieRenderer.GenerateAsync(plan, project.visualStyle, frameFolder, worker.text,
                            (message, value) => monitor.Report((message, value)), token);
                    }
                }

                token.ThrowIfCancellationRequested();
                PlayFilm();
                finished();
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested && overlay != null)
                {
                    status.text = error.Message + "\nСохранённые кадры и озвучка будут использованы при повторе.";
                    status.AddToClassList("movie-error");
                    back.text = "К истории";
                }
            }
            finally
            {
                preparation = null;
                work.Dispose();
                if (overlay == null) ReleaseFilm();
            }
        }

        private static bool FitsDuration(MovieNarration narration) =>
            narration.DurationSeconds >= MinimumFilmSeconds && narration.DurationSeconds <= MaximumFilmSeconds;

        private async System.Threading.Tasks.Task<MovieNarration> PrepareNarrationAsync(
            StoryProject project, StoryRevision revision, CancellationToken token)
        {
            bool repaired = plan.shots.Any(shot => !RussianSpeechText.HasCompleteEnding(shot.spoken));
            string[] original = plan.shots.Select((shot, index) => RussianSpeechText.HasCompleteEnding(shot.spoken)
                ? shot.spoken
                : RussianSpeechText.CompleteSourceParagraph(revision.events[index].text)).ToArray();
            int target = TargetNarrationCharacters;
            int originalLength = NarrationLength(original);
            bool revise = repaired || originalLength < 3000 || originalLength > 4350;
            var narrator = new MovieNarrator(models);
            MovieNarration best = null;
            string[] bestText = null;
            string[] lastText = null;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                string[] narration = original;
                if (revise && attempt < 2)
                {
                    SetProgress("Подгоняю объём рассказа под 2:30–3:30…", 5);
                    narration = await OllamaClient.RewriteNarrationAsync(project, revision, target, token) ?? original;
                }

                if (revise && NarrationLength(narration) > target * 1.10f)
                    narration = FitCompleteSentences(narration, target);

                if (lastText != null && narration.SequenceEqual(lastText, StringComparer.Ordinal))
                {
                    narration = FitCompleteSentences(original, target);
                    if (narration.SequenceEqual(lastText, StringComparer.Ordinal)) continue;
                }
                lastText = narration;

                SetProgress("Проверяю орфографию текста диктора…", 5);
                narration = await OllamaClient.ProofreadNarrationAsync(project.model, narration, token);
                int length = NarrationLength(narration);
                SetProgress("Озвучиваю рассказ одним голосом…", 5);
                var result = await narrator.GenerateAsync(narration, token, (done, total) =>
                    SetProgress($"Озвучка · {done} из {total}", 5 + 35f * done / total));
                UnityEngine.Debug.Log($"Narration attempt {attempt + 1}: {length} characters, {result.DurationSeconds:F1} seconds.");
                if (best == null || Math.Abs(result.DurationSeconds - 180f) < Math.Abs(best.DurationSeconds - 180f))
                {
                    best = result;
                    bestText = narration;
                }
                if (FitsDuration(result)) break;

                target = Mathf.Clamp(Mathf.RoundToInt(length * 180f / result.DurationSeconds), 1200, 9000);
                revise = true;
            }

            if (!FitsDuration(best))
                UnityEngine.Debug.LogWarning($"Narration closest to target: {best.DurationSeconds:F1} seconds. Keeping complete sentences.");
            for (int i = 0; i < bestText.Length; i++) plan.shots[i].spoken = bestText[i];
            return best;
        }

        private static string[] FitCompleteSentences(string[] scenes, int target)
        {
            string[][] sentences = scenes.Select(scene =>
                Regex.Split(scene.Trim(), @"(?<!\b[\p{L}]\.)(?<=[.!?…])\s+(?=[А-ЯЁA-Z«])")).ToArray();
            string[] selected = sentences.Select(scene => scene[0]).ToArray();
            int remaining = target - NarrationLength(selected);
            int[] used = Enumerable.Repeat(1, scenes.Length).ToArray();

            bool added;
            do
            {
                added = false;
                for (int i = 0; i < sentences.Length; i++)
                {
                    if (used[i] >= sentences[i].Length) continue;
                    string sentence = sentences[i][used[i]];
                    int cost = RussianSpeechText.Normalize(sentence).Length + 1;
                    if (cost > remaining) continue;
                    selected[i] += " " + sentence;
                    remaining -= cost;
                    used[i]++;
                    added = true;
                }
            } while (added);
            return selected;
        }

        private static int NarrationLength(string[] scenes) =>
            scenes.Sum(scene => RussianSpeechText.Normalize(scene).Length);

        private async System.Threading.Tasks.Task GenerateLocalFrames(string style,
            IProgress<(string message, float value)> monitor, CancellationToken token)
        {
            var renderer = new MovieIllustrator(models);
            string artDirection = KaggleMovieRenderer.ArtDirection(style);
            int total = plan.shots.Length;
            foreach (var shot in plan.shots)
            {
                token.ThrowIfCancellationRequested();
                string path = FramePath(frameFolder, shot.number);
                if (File.Exists(path)) continue;
                string message = $"Рисую кадр {shot.number}/{total} · {renderer.PreferredModelName ?? "Локальная модель"}";
                monitor.Report((message, (shot.number - 1) * 100f / total));
                IProgress<float> frameProgress = new Progress<float>(value =>
                    monitor.Report((message, ((shot.number - 1) * 100f + value) / total)));
                byte[] png = await renderer.GenerateAsync(shot.image, token, frameProgress, artDirection: artDirection);
                token.ThrowIfCancellationRequested();
                Save(path, png);
            }
        }

        public void Tick()
        {
            if (overlay == null) return;
            if (Input.GetKeyDown(KeyCode.Escape)) { Close(); return; }
            if (clip == null) return;
            if (Input.GetKeyDown(KeyCode.Space) && overlay.focusController?.focusedElement is not UnityEngine.UIElements.Button)
                Toggle();
            if (playing && !audio.isPlaying)
            {
                playing = false;
                completed = true;
                play.text = "Смотреть снова";
            }
            var sample = completed ? clip.samples - 1 : audio.timeSamples;
            Draw(sample, !completed);
        }

        public void Close()
        {
            preparation?.Cancel();
            exportWork?.Cancel();
            overlay?.RemoveFromHierarchy();
            overlay = null;
            shell?.SetEnabled(true);
            if (restoreScreenMode)
            {
                Screen.fullScreenMode = previousScreenMode;
                restoreScreenMode = false;
            }
            ReleaseFilm();
        }

        private void ReleaseFilm()
        {
            audio.Stop();
            audio.clip = null;
            if (clip != null) Object.Destroy(clip);
            if (texture != null) Object.Destroy(texture);
            if (previousTexture != null) Object.Destroy(previousTexture);
            clip = null;
            texture = null;
            previousTexture = null;
            plan = null;
            speech = null;
            currentShot = -1;
            playing = false;
            completed = false;
        }

        private void ShowOverlay(string title)
        {
            shell?.SetEnabled(false);
            overlay = Box("movie-overlay");
            var top = Box("movie-top");
            back = Button("К истории", Close, "movie-back");
            top.Add(back);
            top.Add(Label(title, "movie-title"));
            overlay.Add(top);
            stage = Box("movie-stage");
            var preparing = Box("movie-preparing");
            status = Label("", "movie-status");
            progress = new ProgressBar { lowValue = 0, highValue = 100, title = "Подготовка фильма" };
            progress.AddToClassList("movie-readiness");
            preparing.Add(status);
            preparing.Add(progress);
            stage.Add(preparing);
            overlay.Add(stage);
            root.Add(overlay);
            back.Focus();
        }

        private void SetProgress(string message, float value)
        {
            if (overlay == null || clip != null) return;
            status.text = message;
            progress.value = value;
            progress.title = $"{Mathf.RoundToInt(value)}%";
        }

        private void PlayFilm()
        {
            clip = AudioClip.Create("Дикторская дорожка", speech.Samples.Length, 1, speech.SampleRate, false);
            if (!clip.SetData(speech.Samples, 0)) throw new IOException("Не удалось загрузить дикторскую дорожку.");
            audio.clip = clip;
            audio.loop = false;
            audio.playOnAwake = false;
            audio.spatialBlend = 0;
            back.text = "К истории";
            stage.Clear();
            overlay.AddToClassList("movie-playing");
            var screen = Box("movie-frame");
            previousFrame = Layer();
            frame = Layer();
            screen.Add(previousFrame);
            screen.Add(frame);
            stage.Add(screen);
            stage.RegisterCallback<GeometryChangedEvent>(evt =>
            {
                float width = Mathf.Min(evt.newRect.width, evt.newRect.height * 16f / 9);
                screen.style.width = width;
                screen.style.height = width * 9f / 16;
            });
            float initialWidth = Mathf.Min(stage.layout.width, stage.layout.height * 16f / 9);
            if (initialWidth > 0) { screen.style.width = initialWidth; screen.style.height = initialWidth * 9f / 16; }
            subtitles = Label("", "movie-subtitles");
            stage.Add(subtitles);

            footer = Box("movie-footer");
            seek = new Slider(0, speech.DurationSeconds);
            seek.AddToClassList("movie-seek");
            seek.RegisterValueChangedCallback(change =>
            {
                completed = false;
                if (!playing) play.text = "Продолжить";
                int sample = Mathf.Clamp(Mathf.RoundToInt(change.newValue * clip.frequency), 0, clip.samples - 1);
                audio.timeSamples = sample;
                Draw(sample, false);
            });
            footer.Add(seek);
            var actions = Box("movie-actions");
            play = Button("Пауза", Toggle, "button-primary");
            actions.Add(play);
            actions.Add(Button("С начала", Restart));
            Button captions = null;
            captions = Button("Скрыть субтитры", () =>
            {
                bool show = subtitles.style.display == DisplayStyle.None;
                subtitles.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
                captions.text = show ? "Скрыть субтитры" : "Показать субтитры";
            });
            actions.Add(captions);
            actions.Add(Button("Во весь экран", ToggleScreenMode));
            var export = new Button { text = "Сохранить MP4" };
            var exportStatus = Label("", "movie-time");
            export.clicked += () => ExportMovie(export, exportStatus);
            actions.Add(export);
            time = Label("", "movie-time");
            actions.Add(time);
            actions.Add(Label($"Голос: {speech.EngineName} · {speech.VoiceName}", "movie-time"));
            footer.Add(actions);
            footer.Add(exportStatus);
            overlay.Add(footer);
            SetFrame(0, false);
            Draw(0, false);
            audio.Play();
            playing = true;
        }

        private async void ExportMovie(Button button, Label result)
        {
            if (exportWork != null || speech == null) return;
            using var work = new CancellationTokenSource();
            exportWork = work;
            try
            {
                string destination = MovieMp4Exporter.ChooseFile(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
                if (destination == null) return;
                var frames = plan.shots.Select(shot => FramePath(frameFolder, shot.number)).ToArray();
                button.SetEnabled(false);
                result.text = "Сохраняю фильм…";
                await MovieMp4Exporter.ExportAsync(destination, Path.Combine(folder, "story.wav"), frames,
                    speech.SceneStartSamples, speech.Samples.Length, speech.SampleRate,
                    plan.shots.Select(shot => SplitCaptions(shot.spoken)).ToArray(), work.Token);
                if (result.panel != null) result.text = "MP4 сохранён · " + Path.GetFileName(destination);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (result.panel != null) result.text = error.Message;
            }
            finally
            {
                exportWork = null;
                if (button.panel != null) button.SetEnabled(true);
            }
        }

        private void ToggleScreenMode()
        {
            if (!restoreScreenMode)
            {
                previousScreenMode = Screen.fullScreenMode;
                restoreScreenMode = true;
            }
            Screen.fullScreenMode = Screen.fullScreenMode == FullScreenMode.Windowed
                ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed;
        }

        private void Restart()
        {
            completed = false;
            audio.Stop();
            audio.Play();
            playing = true;
            play.text = "Пауза";
            Draw(0, false);
        }

        private void Toggle()
        {
            if (completed) { Restart(); return; }
            if (playing) audio.Pause();
            else
            {
                int sample = audio.timeSamples;
                audio.Play();
                audio.timeSamples = sample;
            }
            playing = !playing;
            play.text = playing ? "Пауза" : "Продолжить";
        }

        private void Draw(int sample, bool transition)
        {
            int shot = Array.BinarySearch(speech.SceneStartSamples, sample);
            if (shot < 0) shot = ~shot - 1;
            shot = Mathf.Clamp(shot, 0, plan.shots.Length - 1);
            if (shot != currentShot)
            {
                try { SetFrame(shot, transition && shot == currentShot + 1); }
                catch (Exception error)
                {
                    audio.Pause();
                    playing = false;
                    play.text = "Продолжить";
                    seek.SetEnabled(false);
                    play.SetEnabled(false);
                    status = Label(error.Message, "movie-error");
                    footer.Add(status);
                    currentShot = shot;
                    subtitleLines = new[] { "" };
                }
            }
            if (previousTexture != null)
            {
                float opacity = Mathf.Clamp01((Time.unscaledTime - transitionStarted) / 0.3f);
                frame.style.opacity = opacity;
                if (opacity >= 1)
                {
                    previousFrame.image = null;
                    Object.Destroy(previousTexture);
                    previousTexture = null;
                }
            }
            int start = speech.SceneStartSamples[shot];
            int end = shot + 1 < speech.SceneStartSamples.Length ? speech.SceneStartSamples[shot + 1] : clip.samples;
            subtitles.text = SubtitleAt(subtitleLines, (sample - start) / (float)(end - start));
            float seconds = completed ? speech.DurationSeconds : sample / (float)clip.frequency;
            seek.SetValueWithoutNotify(seconds);
            time.text = $"{Clock(seconds)} / {Clock(speech.DurationSeconds)}  ·  Кадр {shot + 1}/{plan.shots.Length}";
        }

        private void SetFrame(int shot, bool blend)
        {
            var next = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!ImageConversion.LoadImage(next, File.ReadAllBytes(FramePath(frameFolder, shot + 1)), true))
                    throw new IOException($"Повреждена зарисовка {shot + 1}.");
            }
            catch
            {
                Object.Destroy(next);
                throw;
            }
            if (previousTexture != null) Object.Destroy(previousTexture);
            previousTexture = blend ? texture : null;
            if (!blend && texture != null) Object.Destroy(texture);
            previousFrame.image = previousTexture;
            texture = next;
            frame.image = texture;
            frame.style.opacity = previousTexture == null ? 1 : 0;
            transitionStarted = Time.unscaledTime;
            currentShot = shot;
            subtitleLines = SplitCaptions(plan.shots[shot].spoken);
        }

        private static string[] SplitCaptions(string text)
        {
            return Regex.Split(text.Trim(), @"(?<=[.!?…])\s+")
                .SelectMany(sentence => Regex.Matches(sentence, @"\S.{0,129}(?=\s|$)|\S{130}")
                    .Cast<Match>().Select(match => match.Value.Trim()))
                .Where(line => line.Length > 0).ToArray();
        }

        private static string SubtitleAt(string[] lines, float fraction)
        {
            if (lines == null || lines.Length == 0) return "";
            int target = Mathf.FloorToInt(Mathf.Clamp01(fraction) * lines.Sum(line => line.Length));
            foreach (var line in lines)
            {
                target -= line.Length;
                if (target < 0) return line;
            }
            return lines[lines.Length - 1];
        }

        private string FilmFolder(StoryProject project, StoryRevision revision)
        {
            return Path.Combine(library, Guid.Parse(project.id).ToString("N"),
                "v1-" + revision.number.ToString(CultureInfo.InvariantCulture));
        }

        private static string FrameFolder(string path, StoryProject project, StoryRevision revision) =>
            Path.Combine(path, (UsesLocalFrames(project) ? LocalVisualProfile : VisualProfile)
                + KaggleMovieRenderer.StyleCacheSuffix(project.visualStyle)
                + (revision.visualTake > 0 ? "-take-" + revision.visualTake.ToString(CultureInfo.InvariantCulture) : ""));

        private static bool UsesLocalFrames(StoryProject project) => project.visualBackend == "local";

        private static MoviePlan ReadPlan(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var value = JsonUtility.FromJson<MoviePlan>(File.ReadAllText(path));
                return value?.shots?.Length == StoryCore.EventCount
                    && value.shots.Select((item, index) => item != null && item.number == index + 1
                        && !string.IsNullOrWhiteSpace(item.spoken) && !string.IsNullOrWhiteSpace(item.image)).All(x => x)
                    ? value : null;
            }
            catch (ArgumentException) { return null; }
        }

        private static string FramePath(string directory, int number) => Path.Combine(directory, $"frame-{number:00}.png");

        private static void Save(string path, byte[] bytes)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }

        private static string Clock(float seconds) => TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss");
        private static VisualElement Box(string name) { var item = new VisualElement(); item.AddToClassList(name); return item; }
        private static Label Label(string value, string name) { var item = new Label(value); item.AddToClassList(name); return item; }
        private static Button Button(string value, Action action, string name = null)
        {
            var item = new Button(action) { text = value };
            if (name != null) item.AddToClassList(name);
            return item;
        }

        private static Image Layer()
        {
            var image = new Image { scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
            image.style.position = Position.Absolute;
            image.style.left = image.style.right = image.style.top = image.style.bottom = 0;
            return image;
        }
    }
}
