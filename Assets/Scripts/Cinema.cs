using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace StoryCinema
{
    public sealed partial class Cinema : MonoBehaviour
    {
        private Archive archive;
        private Story story;
        private List<Story> library = new List<Story>();
        private List<Scene> scenes = new List<Scene>();
        private int selected = 1;
        private bool alternative = true, editing, autoPlay, started, paused, closing;
        private string prompt = "", notes = "", title = "", narration = "", status = "";
        private Vector2 libraryScroll, textScroll;
        private Texture2D picture;
        private AudioSource audioSource;
        private CancellationTokenSource work;
        private string modelDirectory;
        private StoryPlan plan;
        private StoryOutcome outcome;
        private bool secondVoice, hasSecondVoice, editingFrame;
        private string framePrompt = "";
        private GUIStyle heading, eyebrow, body, small, input, button, accentButton, activeButton, archiveItem, selectedArchiveItem;

        private static readonly Color Background = Hex(0x10131a);
        private static readonly Color Panel = Hex(0x191e28);
        private static readonly Color Edge = Hex(0x2c3441);
        private static readonly Color Ink = Hex(0xf2eee7);
        private static readonly Color Muted = Hex(0xaeb6c3);
        private static readonly Color Gold = Hex(0xe7b976);

        private void Awake()
        {
            audioSource = gameObject.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string external = Environment.GetEnvironmentVariable("STORY_CINEMA_MODELS");
            modelDirectory = Path.Combine(root, "LocalModels");
            for (int depth = 0; depth < 2 && !Directory.Exists(modelDirectory); depth++)
            {
                root = Path.GetFullPath(Path.Combine(root, ".."));
                modelDirectory = Path.Combine(root, "LocalModels");
            }
            if (!string.IsNullOrWhiteSpace(external)) modelDirectory = Path.GetFullPath(external);
            try
            {
                string archivePath = Environment.GetEnvironmentVariable("STORY_CINEMA_ARCHIVE");
                archive = new Archive(string.IsNullOrWhiteSpace(archivePath)
                    ? Path.Combine(Application.persistentDataPath, "cinema.sqlite3") : archivePath);
                library = archive.Stories();
                if (library.Count > 0) Open(library[0]);
                else status = "Введите допущение, чтобы начать.";
                if (File.Exists(Path.Combine(modelDirectory, "models.json")))
                    hasSecondVoice = new LocalGeneration(modelDirectory).HasSecondVoice;
                secondVoice = hasSecondVoice && PlayerPrefs.GetInt("SecondVoice", 1) == 1;
            }
            catch (Exception ex) { Report(ex); }
        }

        private void OnDestroy()
        {
            closing = true;
            work?.Cancel();
            archive?.Dispose();
        }

        private void Update()
        {
            if (!started || paused || audioSource.isPlaying) return;
            started = false;
            if (watching)
            {
                if (selected < 15) JumpInFilm(selected + 1);
                else { filmEnded = true; ShowOutcome(); }
                return;
            }
            if (autoPlay && scenes.Exists(scene => scene.Number == selected + 1 && scene.HasVoice))
            {
                Select(selected + 1);
                Play();
            }
        }

        private void OnGUI()
        {
            if (heading == null) MakeStyles();
            if (watching) { DrawFilm(); return; }
            Fill(new Rect(0, 0, Screen.width, Screen.height), Background);
            float scale = Mathf.Min(Screen.width / 1280f, Screen.height / 760f);
            GUI.matrix = Matrix4x4.TRS(new Vector3((Screen.width - 1280 * scale) / 2, (Screen.height - 760 * scale) / 2),
                Quaternion.identity, new Vector3(scale, scale, 1));
            GUI.Label(new Rect(32, 16, 850, 54), "Кинолента", heading);
            GUI.Label(new Rect(1000, 25, 250, 38), "ЛОКАЛЬНАЯ СТУДИЯ", eyebrow);
            Fill(new Rect(32, 80, 1216, 1), Edge);

            DrawLibrary();
            if (showOutcome) DrawOutcome(false);
            else DrawScene();
            Fill(new Rect(32, 704, 1216, 1), Edge);
            GUI.Label(new Rect(32, 710, 1216, 45), status, small);
        }

        private void DrawLibrary()
        {
            Fill(new Rect(32, 96, 315, 592), Panel);
            GUI.Label(new Rect(48, 104, 280, 26), "СОЗДАТЬ ИСТОРИЮ", eyebrow);
            GUI.enabled = work == null && archive != null;
            if (GUI.Button(new Rect(48, 141, 139, 34), "Что, если…", alternative ? activeButton : button)) alternative = true;
            if (GUI.Button(new Rect(192, 141, 139, 34), "Новый сюжет", alternative ? button : activeButton)) alternative = false;
            GUI.Label(new Rect(48, 183, 280, 24), alternative ? "Историческое допущение" : "Завязка новой истории", small);
            prompt = GUI.TextArea(new Rect(48, 209, 283, 75), prompt, 500, input);
            GUI.Label(new Rect(48, 291, 280, 24), "Пожелания  ·  необязательно", small);
            notes = GUI.TextArea(new Rect(48, 317, 283, 52), notes, 500, input);
            GUI.enabled = GUI.enabled && !string.IsNullOrWhiteSpace(prompt);
            if (GUI.Button(new Rect(48, 381, 283, 39), "Создать 15 сцен", accentButton))
            {
                try
                {
                    Open(archive.Create(prompt.Trim(), notes.Trim(), alternative ? "alternative" : "original"));
                    library = archive.Stories();
                    Run();
                }
                catch (Exception ex) { Report(ex); }
            }
            GUI.enabled = work == null && hasSecondVoice;
            if (GUI.Button(new Rect(48, 425, 283, 28), secondVoice ? "Диктор · Дмитрий" : "Диктор · Ирина", button))
            {
                secondVoice = !secondVoice;
                PlayerPrefs.SetInt("SecondVoice", secondVoice ? 1 : 0);
                PlayerPrefs.Save();
            }
            GUI.enabled = work == null;
            Fill(new Rect(48, 462, 283, 1), Edge);
            GUI.Label(new Rect(48, 471, 280, 28), "АРХИВ ИСТОРИЙ", eyebrow);
            libraryScroll = GUI.BeginScrollView(new Rect(48, 504, 283, 168), libraryScroll,
                new Rect(0, 0, 262, Math.Max(168, library.Count * 43)), false, false);
            for (int i = 0; i < library.Count; i++)
            {
                Story item = library[i];
                string label = item.Prompt.Replace('\n', ' ').Replace('\r', ' ');
                GUIStyle style = item.Id == story?.Id ? selectedArchiveItem : archiveItem;
                if (style.CalcSize(new GUIContent(label)).x > 257)
                {
                    int length = label.Length;
                    while (length > 1 && style.CalcSize(new GUIContent(label.Substring(0, length) + "…")).x > 257)
                        length--;
                    label = label.Substring(0, length) + "…";
                }
                if (GUI.Button(new Rect(0, i * 43, 260, 37), label, style))
                    Open(item);
            }
            GUI.EndScrollView();
            GUI.enabled = true;
        }

        private void DrawScene()
        {
            const int x = 368;
            Fill(new Rect(x, 96, 880, 592), Panel);
            if (story == null)
            {
                GUI.Label(new Rect(x + 24, 130, 830, 65), "Первый кадр", heading);
                GUI.Label(new Rect(x + 24, 202, 770, 65),
                    "Измените ход исторического события или задайте завязку. Когда сцены будут готовы, здесь появятся кадры и озвучка.", body);
                return;
            }

            Scene scene = Current();
            int complete = scenes.FindAll(item => item.HasImage && item.HasVoice).Count;
            GUI.Label(new Rect(x + 16, 106, 650, 30),
                $"{(story.Mode == "alternative" ? "АЛЬТЕРНАТИВНАЯ ИСТОРИЯ" : "ОРИГИНАЛЬНАЯ ИСТОРИЯ")}    •    {complete} / 15 ГОТОВО", eyebrow);
            if (work != null)
            {
                if (GUI.Button(new Rect(1090, 106, 142, 32), "Остановить", button)) work.Cancel();
            }
            else if (complete < 15 && !editing && !editingFrame && GUI.Button(new Rect(1090, 106, 142, 32), "Продолжить", accentButton))
                Run();
            else if (complete == 15 && !editing && !editingFrame)
            {
                if (GUI.Button(new Rect(912, 106, 144, 32), "Итоги истории", button)) ShowOutcome();
                if (GUI.Button(new Rect(1064, 106, 168, 32), "Смотреть фильм", accentButton)) StartFilm();
            }

            for (int i = 1; i <= 15; i++)
            {
                Scene entry = scenes.Find(item => item.Number == i);
                GUI.enabled = !editing && !editingFrame && entry != null;
                string label = i.ToString("00") + (entry?.FrameNeedsReview == true ? " !" : "");
                if (GUI.Button(new Rect(x + 16 + (i - 1) * 57, 151, 51, 34), label, i == selected ? activeButton : button))
                    Select(i);
            }
            GUI.enabled = true;
            Rect screen = new Rect(x + 16, 202, 510, 336);
            Fill(screen, Background);
            if (picture != null)
            {
                GUI.DrawTexture(screen, picture, ScaleMode.ScaleToFit);
                Fill(new Rect(screen.x, screen.yMax - 27, screen.width, 27), Background);
                GUI.Label(new Rect(screen.x + 8, screen.yMax - 27, 494, 27),
                    scene?.FrameNeedsReview == true ? "КАДР ТРЕБУЕТ ПРОВЕРКИ" : "ВЫМЫШЛЕННЫЙ СЦЕНАРИЙ", eyebrow);
            }
            else GUI.Label(new Rect(screen.x + 18, screen.y + 140, 475, 56), scene == null ? "Сцена ещё не написана" : "Кадр ожидает генерации", body);

            const int rx = x + 548;
            if (editingFrame)
            {
                GUI.Label(new Rect(rx, 200, 315, 32), "ОПИСАНИЕ КАДРА НА АНГЛИЙСКОМ", eyebrow);
                framePrompt = GUI.TextArea(new Rect(rx, 239, 315, 224), framePrompt, 750, input);
                GUI.enabled = !string.IsNullOrWhiteSpace(framePrompt);
                if (GUI.Button(new Rect(rx, 503, 180, 35), "Сгенерировать кадр", accentButton))
                {
                    editingFrame = false;
                    Run(true, framePrompt.Trim());
                }
                GUI.enabled = true;
                if (GUI.Button(new Rect(rx + 189, 503, 126, 35), "Отмена", button)) editingFrame = false;
            }
            else if (editing)
            {
                title = GUI.TextField(new Rect(rx, 204, 315, 36), title, 100, input);
                narration = GUI.TextArea(new Rect(rx, 250, 315, 185), narration, 500, input);
                GUI.Label(new Rect(rx, 442, 315, 57), "Будут пересозданы медиа этой сцены и все следующие события.", small);
                GUI.enabled = !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(narration);
                if (GUI.Button(new Rect(rx, 503, 180, 35), "Сохранить правку", accentButton))
                {
                    try
                    {
                        archive.Edit(story.Id, selected, title.Trim(), narration.Trim());
                        plan = null;
                        outcome = null;
                        editing = false;
                        Refresh();
                        Select(selected);
                        Run();
                    }
                    catch (Exception ex) { Report(ex); }
                }
                GUI.enabled = true;
                if (GUI.Button(new Rect(rx + 189, 503, 126, 35), "Отмена", button)) editing = false;
            }
            else
            {
                GUI.Label(new Rect(rx, 200, 315, 25), $"СЦЕНА {selected:00} / 15", eyebrow);
                var content = scene == null ? "Текст появится после генерации." : scene.Text.title + "\n\n" + scene.Text.narration;
                float textHeight = Mathf.Max(258, body.CalcHeight(new GUIContent(content), 289));
                textScroll = GUI.BeginScrollView(new Rect(rx, 236, 315, 262), textScroll, new Rect(0, 0, 289, textHeight));
                GUI.Label(new Rect(0, 0, 289, textHeight), content, body);
                GUI.EndScrollView();
                GUI.enabled = scene != null && work == null;
                if (GUI.Button(new Rect(rx, 503, 315, 35), "Редактировать сцену", button))
                {
                    title = scene.Text.title;
                    narration = scene.Text.narration;
                    editing = true;
                }
                GUI.enabled = true;
            }

            GUI.enabled = selected > 1 && !editing && !editingFrame;
            if (GUI.Button(new Rect(x + 16, 552, 51, 38), "‹", button)) Select(selected - 1);
            GUI.enabled = !editing && !editingFrame && scenes.Exists(item => item.Number == selected + 1);
            if (GUI.Button(new Rect(x + 449, 552, 77, 38), "Далее ›", button)) Select(selected + 1);
            GUI.enabled = audioSource.clip != null && !editing;
            if (GUI.Button(new Rect(x + 75, 552, 153, 38), started && !paused ? "Пауза" : paused ? "Продолжить звук" : "Воспроизвести", accentButton))
                Play();
            if (GUI.Button(new Rect(x + 236, 552, 75, 38), "Стоп", button)) StopAudio();
            autoPlay = GUI.Toggle(new Rect(x + 322, 555, 122, 32), autoPlay, "Автопереход");
            GUI.enabled = work == null && scene != null && !editing && !editingFrame;
            if (GUI.Button(new Rect(rx, 552, 154, 38), "Править кадр", button))
            {
                framePrompt = scene.Text.visual;
                editingFrame = true;
            }
            if (GUI.Button(new Rect(rx + 162, 552, 153, 38), "Обновить голос", button)) Run(false);
            GUI.enabled = true;
            GUI.Label(new Rect(x + 16, 613, 848, 53), story.Prompt, small);
        }

        private async void Run(bool? replaceImage = null, string customFrame = null)
        {
            if (work != null || story == null) return;
            using (var source = new CancellationTokenSource())
            {
                work = source;
                CancellationToken token = source.Token;
                var current = story;
                try
                {
                    var generation = new LocalGeneration(modelDirectory);
                    if (replaceImage.HasValue)
                    {
                        Scene scene = Current();
                        bool image = replaceImage.Value;
                        if (image && customFrame == null && string.IsNullOrWhiteSpace(scene.Text.visual))
                            await generation.CheckText(token);
                        await GenerateMedia(generation, current, scene, image, token, customFrame);
                        status = image && generation.LastFrameNeedsReview
                            ? "Кадр сохранён. Соответствие сцене требует проверки. Описание можно уточнить."
                            : "Медиа сцены обновлено.";
                        return;
                    }
                    if (scenes.Count < 15 || outcome == null || scenes.Exists(scene => NeedsPreparation(scene)))
                        await generation.CheckText(token);
                    if (scenes.Count < 15 || scenes.Exists(scene => !scene.HasVoice)) generation.CheckMedia(false, secondVoice);
                    if (scenes.Count < 15 || scenes.Exists(scene => !scene.HasImage)) generation.CheckMedia(true);

                    if (scenes.Count < 15)
                    {
                        status = "Qwen  ·  Карточка истории и план из 15 событий";
                        plan = await generation.Plan(current, plan, scenes, partial =>
                        {
                            token.ThrowIfCancellationRequested();
                            plan = partial;
                            archive.SaveStoryData(current.Id, true, JsonUtility.ToJson(partial));
                        }, token);
                    }
                    for (int number = scenes.Count + 1; number <= 15; number++)
                    {
                        status = $"Qwen  ·  Сценарий {number:00} / 15";
                        var result = await generation.Write(plan, number, scenes, token);
                        token.ThrowIfCancellationRequested();
                        archive.Add(current.Id, number, result);
                        Refresh();
                    }
                    foreach (Scene scene in scenes.ToArray())
                        if (NeedsPreparation(scene)) await PrepareScene(generation, current, scene, token);
                    try
                    {
                        if (outcome == null) await SaveOutcome(generation, current, token);
                    }
                    catch (InvalidOperationException ex) { Debug.LogWarning(ex.Message); }
                    // Finish one scene at a time so a stopped run leaves playable scenes.
                    var framesToReview = new List<int>();
                    foreach (Scene scene in scenes.ToArray())
                    {
                        if (!scene.HasVoice) await GenerateMedia(generation, current, scene, false, token);
                        if (!scene.HasImage)
                        {
                            await GenerateMedia(generation, current, scene, true, token);
                            if (generation.LastFrameNeedsReview) framesToReview.Add(scene.Number);
                        }
                    }
                    status = framesToReview.Count > 0 ? "Фильм собран. Проверьте кадры сцен " + string.Join(", ", framesToReview) + "." :
                        outcome == null ? "Фильм готов. Итоги можно сформировать отдельно." : "История готова к просмотру.";
                }
                catch (OperationCanceledException) { status = "Генерация остановлена. Готовые результаты сохранены."; }
                catch (Exception ex) { if (!closing) Report(ex); }
                finally { work = null; }
            }
        }

        private static bool NeedsPreparation(Scene scene) =>
            !scene.HasImage && string.IsNullOrWhiteSpace(scene.Text.visual);

        private async Task PrepareScene(LocalGeneration generation, Story current, Scene scene, CancellationToken token)
        {
            status = $"Qwen  ·  Кадр и речь {scene.Number:00} / 15";
            var result = await generation.Prepare(plan, scene.Text, token);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(scene.Text.visual))
            {
                scene.Text.visual = result.ImagePrompt(plan);
                archive.SetVisual(current.Id, scene.Number, scene.Text.visual);
            }
            Refresh();
        }

        private async Task GenerateMedia(LocalGeneration generation, Story current, Scene scene, bool image, CancellationToken token,
            string customFrame = null)
        {
            if (image && customFrame == null && string.IsNullOrWhiteSpace(scene.Text.visual))
                await PrepareScene(generation, current, scene, token);
            var text = customFrame == null ? scene.Text : new SceneText { visual = customFrame };
            status = $"{(image ? "Stable Diffusion" : "Piper")}  ·  Сцена {scene.Number:00} / 15";
            byte[] bytes = await generation.Media(text, image, token, secondVoice);
            token.ThrowIfCancellationRequested();
            archive.SaveMedia(current.Id, scene.Number, image, bytes, customFrame,
                image ? null : SpeechText.Prepare(text.narration), generation.LastFrameNeedsReview);
            Refresh();
            if (scene.Number == selected) LoadMedia(image);
        }

        private void Open(Story selectedStory)
        {
            story = selectedStory;
            editing = editingFrame = showOutcome = false;
            plan = ReadData<StoryPlan>(true);
            outcome = ReadData<StoryOutcome>(false);
            Refresh();
            Select(1);
            status = "История открыта.";
        }

        private Scene Current() => scenes.Find(scene => scene.Number == selected);
        private void Refresh() => scenes = archive.Scenes(story.Id);

        private void Select(int number)
        {
            selected = number;
            textScroll = Vector2.zero;
            LoadMedia(true);
            LoadMedia(false);
        }

        private void LoadMedia(bool image)
        {
            try
            {
                byte[] bytes = image || Current()?.HasVoice == true ? archive.Media(story.Id, selected, image) : null;
                if (image)
                {
                    if (picture != null) Destroy(picture);
                    picture = null;
                    if (bytes == null) return;
                    var texture = new Texture2D(2, 2);
                    if (texture.LoadImage(bytes, true)) picture = texture;
                    else Destroy(texture);
                }
                else
                {
                    StopAudio();
                    if (audioSource.clip != null) Destroy(audioSource.clip);
                    audioSource.clip = bytes == null ? null : Wav(bytes);
                }
            }
            catch (Exception ex) { Report(ex); }
        }

        private void Play()
        {
            if (audioSource.clip == null) return;
            if (paused) audioSource.UnPause();
            else if (started) { audioSource.Pause(); paused = true; return; }
            else audioSource.Play();
            paused = false;
            started = true;
        }

        private void StopAudio()
        {
            audioSource.Stop();
            started = paused = false;
        }

        private static AudioClip Wav(byte[] bytes)
        {
            using (var reader = new BinaryReader(new MemoryStream(bytes)))
            {
                int channels = 0, rate = 0;
                short format = 0, bits = 0;
                byte[] pcm = null;
                reader.BaseStream.Position = 12;
                while (reader.BaseStream.Position + 8 <= bytes.Length)
                {
                    int id = reader.ReadInt32(), size = reader.ReadInt32();
                    long end = reader.BaseStream.Position + size;
                    if (size < 0 || end > bytes.Length) break;
                    if (id == 0x20746d66 && size >= 16)
                    {
                        format = reader.ReadInt16();
                        channels = reader.ReadInt16();
                        rate = reader.ReadInt32();
                        reader.ReadInt32();
                        reader.ReadInt16();
                        bits = reader.ReadInt16();
                    }
                    else if (id == 0x61746164) pcm = reader.ReadBytes(size);
                    reader.BaseStream.Position = end + (size & 1);
                }
                if (format != 1 || bits != 16 || channels < 1 || rate <= 0 || pcm == null || pcm.Length < 2 * channels)
                    throw new InvalidDataException("Озвучка должна быть в формате PCM WAV 16 бит.");
                var samples = new float[pcm.Length / 2];
                for (int i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(pcm, i * 2) / 32768f;
                var clip = AudioClip.Create("Озвучка сцены", samples.Length / channels, channels, rate, false);
                clip.SetData(samples, 0);
                return clip;
            }
        }

        private void Report(Exception ex)
        {
            status = ex.Message;
            Debug.LogException(ex);
        }

        private void MakeStyles()
        {
            heading = Text(42, Ink, FontStyle.Bold);
            eyebrow = Text(13, Gold, FontStyle.Bold);
            body = Text(19, Ink);
            small = Text(14, Muted);
            input = new GUIStyle(GUI.skin.textArea) {
                fontSize = 15, wordWrap = true, padding = new RectOffset(9, 9, 7, 7)
            };
            input.normal.textColor = input.focused.textColor = Ink;
            input.normal.background = Solid(Background);
            input.hover.background = Solid(Background);
            input.focused.background = Solid(Hex(0x222a37));
            button = Button(Edge, Ink);
            activeButton = Button(Hex(0x514334), Gold);
            accentButton = Button(Gold, Background);
            archiveItem = ArchiveButton(button);
            selectedArchiveItem = ArchiveButton(activeButton);
        }

        private static GUIStyle ArchiveButton(GUIStyle style) => new GUIStyle(style) {
            alignment = TextAnchor.MiddleLeft, padding = new RectOffset(10, 10, 0, 0)
        };

        private static GUIStyle Text(int size, Color color, FontStyle weight = FontStyle.Normal) =>
            new GUIStyle(GUI.skin.label) {
                fontSize = size, fontStyle = weight, wordWrap = true, richText = false,
                normal = { textColor = color }, alignment = TextAnchor.UpperLeft
            };

        private static GUIStyle Button(Color background, Color foreground)
        {
            var result = new GUIStyle(GUI.skin.button) { fontSize = 14, fontStyle = FontStyle.Bold, richText = false, border = new RectOffset() };
            result.normal.background = Solid(background);
            result.hover.background = Solid(Color.Lerp(background, Color.white, 0.12f));
            result.active.background = Solid(Color.Lerp(background, Color.black, 0.14f));
            result.focused.background = result.normal.background;
            result.normal.textColor = result.hover.textColor = result.active.textColor = result.focused.textColor = foreground;
            return result;
        }

        private static Texture2D Solid(Color color)
        {
            var texture = new Texture2D(1, 1);
            texture.SetPixel(0, 0, color);
            texture.Apply();
            return texture;
        }

        private static void Fill(Rect rect, Color color)
        {
            Color old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = old;
        }

        private static Color Hex(int rgb) => new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
    }
}
