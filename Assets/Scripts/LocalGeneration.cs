using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace StoryCinema
{
    [Serializable]
    internal sealed class ModelFiles
    {
        public string textModel, imageExe, checkpoint, piperPython, voiceModel, secondVoiceModel, frameReviewModel;
    }

    internal sealed class LocalGeneration
    {
        private const string Endpoint = "http://127.0.0.1:11434/api/";
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(Endpoint),
            Timeout = Timeout.InfiniteTimeSpan
        };
        private static readonly string[] DramaticBeats =
        {
            "Покажи завязку в действии. Назови героя и его конкретную цель.",
            "Поставь новое препятствие на пути героя. Дай ему принять первое решение.",
            "Покажи результат этого решения и реакцию нового участника событий.",
            "Введи неожиданное осложнение, которое заставит героя изменить подход.",
            "Покажи попытку героя обойти препятствие. У решения должна быть цена.",
            "Покажи, как последствия решения затрагивают людей за пределами окружения героя.",
            "Обнаружь новый факт о главном конфликте через уже введённого героя или предмет.",
            "Поставь героя перед выбором с двумя потерями. Покажи, что он выбирает.",
            "Покажи конкретный ущерб или потерю из-за этого выбора.",
            "Дай герою опереться на неожиданного союзника или уже показанную деталь.",
            "Покажи подготовку последнего плана и то, что поставлено на карту.",
            "Начни исполнение плана. Покажи сбой и вынужденную импровизацию.",
            "Доведи конфликт до кульминации. Покажи поступок героя, который меняет исход.",
            "Покажи прямое последствие кульминации для героя и окружающего мира.",
            "Заверши историю конкретным финальным кадром и закрой главный вопрос завязки."
        };
        private readonly string directory;
        private readonly ModelFiles files;
        [Serializable] private sealed class Request { public string model, prompt, system, format = "__SCHEMA__"; public bool stream = false; public int keep_alive = 60; public Options options = new Options(); }
        [Serializable] private sealed class Options { public int num_ctx = 8192, num_predict = 720; public float temperature = 0.65f; }
        [Serializable] private sealed class Reply { public string response, done_reason; }
        [Serializable] private sealed class ModelList { public ModelTag[] models; }
        [Serializable] private sealed class ModelTag { public string name; }
        [Serializable] private sealed class FrameReviewRequest
        {
            public string model, prompt;
            public string[] images;
            public bool stream = false;
            public int keep_alive = 0;
            public Options options = new Options { num_ctx = 2048, num_predict = 70, temperature = 0 };
        }

        public bool LastFrameNeedsReview { get; private set; }

        public LocalGeneration(string directory)
        {
            this.directory = directory;
            string config = Path.Combine(directory, "models.json");
            if (!File.Exists(config))
                throw new InvalidOperationException("Сначала запустите Setup-Models.ps1. Не найден файл " + config);
            files = JsonUtility.FromJson<ModelFiles>(File.ReadAllText(config));
            if (files == null || string.IsNullOrWhiteSpace(files.textModel))
                throw new InvalidOperationException("Укажите textModel в models.json.");
            string modelOverride = Environment.GetEnvironmentVariable("STORY_CINEMA_TEXT_MODEL");
            if (!string.IsNullOrWhiteSpace(modelOverride)) files.textModel = modelOverride;
            if (string.IsNullOrWhiteSpace(files.secondVoiceModel))
                files.secondVoiceModel = "ru_RU-dmitri-medium.onnx";
        }

        public bool HasSecondVoice => File.Exists(Path.Combine(directory, files.secondVoiceModel)) &&
            File.Exists(Path.Combine(directory, files.secondVoiceModel + ".json"));

        private string Voice(bool second) => second && HasSecondVoice ? files.secondVoiceModel : files.voiceModel;

        public async Task CheckText(CancellationToken token)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, "tags"))
            {
                string data;
                try { data = await Send(request, 5, token); }
                catch (IOException ex) { throw new IOException("Запустите Ollama на этом компьютере. " + ex.Message, ex); }
                var models = JsonUtility.FromJson<ModelList>(data)?.models;
                if (models == null || !Array.Exists(models, model => model.name == files.textModel || model.name == files.textModel + ":latest"))
                    throw new InvalidOperationException("Загрузите текстовую модель: ollama pull " + files.textModel);
            }
        }

        public void CheckMedia(bool image, bool second = false)
        {
            if (image)
            {
                RequiredFile(files.imageExe);
                RequiredFile(files.checkpoint);
            }
            else
            {
                RequiredFile(files.piperPython);
                RequiredFile(Voice(second));
                RequiredFile(Voice(second) + ".json");
            }
        }

        public async Task<StoryPlan> Plan(Story story, StoryPlan plan, List<Scene> scenes,
            Action<StoryPlan> save, CancellationToken token)
        {
            if (plan == null)
            {
                plan = await Ask<StoryPlan>(Fields("hero", "goal", "obstacle", "setting", "divergence", "turn", "climax", "ending", "cast", "style"),
                    "Создай карточку сценария. hero: герой, goal: конкретная цель, obstacle: препятствие, " +
                    "setting: место, эпоха и начальное положение, divergence: точка расхождения или завязка, " +
                    "turn: новый факт или необратимый выбор в середине, меняющий план героя. " +
                    "climax: решающий физический поступок героя и его непосредственный результат. " +
                    "ending: одно законченное предложение о конкретной перемене в мире после кульминации. " +
                    "turn, climax и ending должны описывать разные события. cast: постоянные видимые приметы героев. " +
                    "style: английское описание визуального жанра. Все поля краткие.",
                    Premise(story) + "\nУже утверждённые сцены:\n" + History(scenes, true),
                    p => Field(p.hero, 150) && Field(p.goal, 250) && Field(p.obstacle, 250) &&
                        Field(p.setting, 300) && Field(p.divergence, 300) && Field(p.ending, 400) &&
                        Field(p.turn, 250) && Field(p.climax, 250) &&
                        Field(p.cast, 350) && Field(p.style, 150), 1200, token);
                plan.beats = new List<Beat>();
                foreach (var scene in scenes)
                    plan.beats.Add(new Beat { cause = "Утверждённая сцена", action = scene.Text.narration,
                        effect = State(scene) });
                save(plan);
            }
            if (plan.beats.Count == 0)
            {
                try
                {
                    var outline = await Ask<StoryOutline>(OutlineSchema(),
                        "Спланируй один фильм из ровно 15 разных, последовательно связанных событий. Все поля на русском, до 12 слов каждое. " +
                        "cause: причина из предыдущей сцены. action: наблюдаемый поступок с предметом или персонажем. effect: новое положение дел. " +
                        "Сцены 1–7 показывают подготовку, попытки и осложнение. Сцена 8 меняет план героя. Сцены 9–12 показывают цену решения и подготовку. " +
                        "В 13-й происходит кульминация, в 14-й видны её последствия, в 15-й показан изменившийся мир. " +
                        "Сохрани время, имена и правила мира. Каждое новое действие продвигает конфликт. Используй конкретные факты, а не общие оценки.",
                        Premise(story) + $"\nМир: {plan.setting}\nГерой: {plan.hero}\nЦель: {plan.goal}\nПрепятствие: {plan.obstacle}" +
                        $"\nЗавязка: {plan.divergence}\nПоворот: {plan.turn}\nКульминация: {plan.climax}\nИтог: {plan.ending}",
                        ValidOutline, 4000, token, attempts: 1);
                    foreach (Beat beat in outline.beats)
                    {
                        if (plan.beats.Count > 0) beat.cause = plan.beats[plan.beats.Count - 1].effect;
                        plan.beats.Add(beat);
                    }
                    save(plan);
                }
                catch (InvalidOperationException ex) when (ex.InnerException is FormatException || ex.InnerException is ArgumentException)
                {
                    // Use short requests if the model cannot produce a complete outline in one response.
                }
            }
            while (plan.beats.Count < 15)
            {
                int index = plan.beats.Count;
                if (index == 14)
                {
                    plan.beats.Add(new Beat { cause = plan.beats[index - 1].effect,
                        action = plan.ending, effect = plan.ending });
                    save(plan);
                    break;
                }
                var beat = await Ask<Beat>(Fields("cause", "action", "effect"),
                    "Спланируй одно новое событие фильма. На русском, каждое поле до 15 слов. " +
                    "cause продолжает последнее последствие, action описывает новый наблюдаемый поступок, " +
                    "effect описывает конкретное изменение в мире после него. Мысли, чувства и намерения сами по себе событием не являются. " +
                    "Держись исходного конфликта. Сохраняй имена, жанр и правила мира. " +
                    "Используй уже показанные предметы и персонажей для развязки. Действие должно отличаться от предыдущих действий.",
                    $"Мир: {plan.setting}\nГерой: {plan.hero}\nЦель: {plan.goal}\nПрепятствие: {plan.obstacle}\n" +
                    $"Завязка: {plan.divergence}\nБлижайший ориентир: {Milestone(plan, index)}\nДопущение автора: {story.Prompt}\nПредыдущие действия:\n" +
                    string.Join("\n", plan.beats.GetRange(Math.Max(0, index - 5), Math.Min(5, index)).ConvertAll(item => item.action)) +
                    (index == 0 ? "" : "\nПоследнее последствие: " + plan.beats[index - 1].effect) +
                    $"\nСобытие {index + 1} из 15. Задача: {DramaticBeats[index]}" +
                    (index == 7 || index == 12 ? " Покажи соответствующее ориентиру событие именно сейчас." :
                        index < 12 ? " Покажи только очередной шаг к ориентиру, сохрани его для будущей сцены." : "") +
                    (index > 2 ? " Не вводи новую угрозу, способ спасения или центрального героя с нуля." : ""),
                    b => Field(b.cause, 300) && Field(b.action, 240) && Field(b.effect, 240) &&
                        !plan.beats.Exists(item => string.Equals(Sentence(item.action), Sentence(b.action),
                            StringComparison.OrdinalIgnoreCase) || (SimilarNarration(item.action, b.action) &&
                            SimilarNarration(item.effect, b.effect))), 600, token, attempts: 5,
                    correction: b => "Не используй это действие и результат повторно: " + b.action + " → " + b.effect);
                if (index > 0) beat.cause = plan.beats[index - 1].effect;
                plan.beats.Add(beat);
                save(plan);
            }

            if (scenes.Count == 0 && !plan.reviewed)
            {
                var outline = await ReviewOutline(story, new StoryOutline { beats = plan.beats.ToArray() }, token);
                for (int i = 1; i < outline.beats.Length; i++)
                    outline.beats[i].cause = outline.beats[i - 1].effect;
                plan.beats = new List<Beat>(outline.beats);
                plan.reviewed = true;
                save(plan);
            }
            return plan;
        }

        private static string OutlineSchema() =>
            "{\"type\":\"object\",\"properties\":{\"beats\":{\"type\":\"array\",\"minItems\":15,\"maxItems\":15," +
            "\"items\":" + Fields("cause", "action", "effect") + "}},\"required\":[\"beats\"],\"additionalProperties\":false}";

        private async Task<StoryOutline> ReviewOutline(Story story, StoryOutline outline, CancellationToken token)
        {
            var timeline = new StringBuilder();
            for (int i = 0; i < outline.beats.Length; i++)
                timeline.AppendLine($"{i + 1}. {outline.beats[i].action} → {outline.beats[i].effect}");
            try
            {
                return await Ask<StoryOutline>(OutlineSchema(),
                    "Ты редактор раскадровки. Исправь хронологию и повторы, верни ровно 15 последовательных событий. " +
                    "Один поступок совершается только один раз. Его последствия возможны только в следующих сценах. " +
                    "Если два эпизода показывают один поступок, оставь его в кульминации, а ранний эпизод замени конкретной подготовкой. " +
                    "Сохрани персонажей, исходное допущение, поворот и финальный результат. " +
                    "В каждом поле не более 12 слов. cause объясняет связь с предыдущим событием.",
                    Premise(story) + "\nСобытия для редактирования:\n" + timeline,
                    ValidOutline, 3700, token, attempts: 1);
            }
            catch (InvalidOperationException ex) when (ex.InnerException is FormatException || ex.InnerException is ArgumentException)
            {
                return outline;
            }
        }

        private static bool ValidOutline(StoryOutline outline)
        {
            if (outline.beats == null || outline.beats.Length != 15) return false;
            var accepted = new List<Beat>();
            foreach (Beat beat in outline.beats)
            {
                if (beat == null || !Field(beat.cause, 230) || !Field(beat.action, 230) || !Field(beat.effect, 230) ||
                    accepted.Exists(item => SimilarNarration(item.action, beat.action) || SimilarNarration(item.effect, beat.effect)))
                    return false;
                accepted.Add(beat);
            }
            return true;
        }

        private static string Milestone(StoryPlan plan, int index)
        {
            if (index < 8 && !string.IsNullOrWhiteSpace(plan.turn)) return "сцена 8 — " + plan.turn;
            if (index < 13 && !string.IsNullOrWhiteSpace(plan.climax)) return "сцена 13 — " + plan.climax;
            return "сцена 15 — " + plan.ending;
        }

        public async Task<SceneText> Write(StoryPlan plan, int number, List<Scene> previous, CancellationToken token)
        {
            Beat beat = plan.beats[number - 1];
            string action = Sentence(beat.action);
            string effect = Sentence(beat.effect);
            string plannedText = action == effect ? action : action + " " + effect;
            var recent = previous.GetRange(Math.Max(0, previous.Count - 3), Math.Min(3, previous.Count));
            try
            {
                var scene = await Ask<SceneText>(Fields("title", "narration"),
                    "Отредактируй заданное событие как короткий текст для диктора на русском. " +
                    "title — название конкретного поступка, narration — до трёх предложений. " +
                    "Сохрани действие и его результат. Добавь только детали, которые не меняют событие. " +
                    "Прошлые сцены уже увидены зрителем.",
                    $"Мир: {plan.setting}\nГерой: {plan.hero}\nНедавние последствия:\n{History(recent, false)}" +
                    $"\nСцена {number}. Причина: {beat.cause}\nТекст события, который нужно сохранить: {plannedText}",
                    s => Field(s.title, 100) && Field(s.narration, 500) &&
                        !s.title.StartsWith("Уникальный", StringComparison.OrdinalIgnoreCase) &&
                        !previous.Exists(p => string.Equals(p.Text.title, s.title, StringComparison.OrdinalIgnoreCase) ||
                            SimilarNarration(p.Text.narration, s.narration)) &&
                        SharesAction(s.narration, beat.action) && SharesAction(s.narration, beat.effect), 480, token);
                scene.state = beat.effect;
                return scene;
            }
            catch (InvalidOperationException ex) when (ex.InnerException is FormatException || ex.InnerException is ArgumentException)
            {
                string title = beat.action.Trim().TrimEnd('.', '!', '?');
                if (title.Length > 80) title = title.Substring(0, 79) + "…";
                if (previous.Exists(p => string.Equals(p.Text.title, title, StringComparison.OrdinalIgnoreCase)))
                    title = $"{number:00} · {title}";
                return new SceneText { title = title, narration = plannedText, state = beat.effect };
            }
        }

        private static string Sentence(string text)
        {
            string value = text.Trim();
            return ".!?…".Contains(value[value.Length - 1].ToString()) ? value : value + ".";
        }

        private static bool SharesAction(string narration, string eventText)
        {
            var words = Regex.Matches(eventText.ToLowerInvariant(), @"\p{L}{5,}");
            if (words.Count == 0) return true;
            int present = 0;
            foreach (Match word in words)
                if (narration.IndexOf(word.Value.Substring(0, 4), StringComparison.OrdinalIgnoreCase) >= 0) present++;
            return present * 2 >= words.Count;
        }

        public async Task<ScenePreparation> Prepare(StoryPlan plan, SceneText scene, CancellationToken token)
        {
            string context = $"Приметы героев: {plan?.cast}\nМир: {plan?.setting}\nСцена: {scene.title}\n{scene.narration}";
            try
            {
                return await Ask<ScenePreparation>(Fields("place", "light", "person", "action", "prop"),
                "Подготовь ровно один видимый кадр по утверждённой сцене. На английском: place (место и эпоха), " +
                "light (время суток и свет), person (видимый герой и постоянные приметы), action (одно наблюдаемое действие), " +
                "prop (важный предмет из сцены крупно на переднем плане). Выбирай действие из текста и показывай физический контакт героя с предметом. " +
                "Используй видимые характеристики вместо имён. Действие должно быть видно в одном кадре. " +
                "Соблюдай жанр, не добавляй место или персонажа из другой сцены.",
                context,
                s => Field(s.place, 150) && Field(s.light, 100) && Field(s.person, 180) &&
                    Field(s.action, 170) && Field(s.prop, 120) &&
                    Regex.IsMatch(s.action, "[A-Za-z]") && !Regex.IsMatch(s.action, "[А-Яа-яЁё]"), 700, token);
            }
            catch (InvalidOperationException ex) when (ex.InnerException is FormatException || ex.InnerException is ArgumentException)
            {
                return await Ask<ScenePreparation>(Fields("action"),
                    "Write a short English picture prompt. Start with the main object close to the camera, then the character's visible action and setting. " +
                    "Use visual characteristics instead of names. Show one still image.",
                    context, p => Field(p.action, 480) && Regex.IsMatch(p.action, "[A-Za-z]"), 480, token);
            }
        }

        public async Task<StoryOutcome> Summarize(Story story, List<Scene> scenes, CancellationToken token)
        {
            var facts = HistoricalFacts.For(story);
            string[] focus = { "Первое переломное решение", "Изменение для общества или мира", "Результат финала" };
            var cards = new List<OutcomeCard>();
            string context = Premise(story) + "\nСобытия законченного фильма:\n" + History(scenes, true);
            for (int i = 0; i < focus.Length; i++)
            {
                var fact = i < facts.Count ? facts[i] : null;
                string topic = fact == null ? focus[i] :
                    $"Если фильм прямо показывает это, сравни итог с фактом: {fact.Text} ID: {fact.Id}. Иначе тема: {focus[i]}.";
                try
                {
                    var card = await Ask<OutcomeCard>(FieldsWithNumber("scene", "title", "before", "after", "impact", "fact", "proof"),
                        "Сделай одну карточку итогов фильма на русском. title: тема изменения. before: положение в начале фильма. " +
                        "after: конкретный результат с именем или страной, если они известны. impact: почему это повлияло на мир. " +
                        "scene: номер сцены, где изменение показано. fact: указанный ID только при прямом сравнении, иначе пустая строка. " +
                        "proof: дословный фрагмент этой сцены, показывающий отличающийся факт. Без прямого сравнения оставь пустую строку. " +
                        "Бери результат из текста сцен. Не вводи новых фактов и рейтингов.",
                        context + "\nНе повторяй предыдущие карточки: " + string.Join(", ", cards.ConvertAll(item => item.title)) +
                        "\nТема этой карточки: " + topic,
                        c => scenes.Exists(s => s.Number == c.scene) && Field(c.title, 110) && Field(c.before, 270) &&
                            Field(c.after, 270) && Field(c.impact, 300) &&
                            (string.IsNullOrEmpty(c.fact) || c.fact == fact?.Id) &&
                            !cards.Exists(item => SimilarNarration(item.after, c.after) ||
                                string.Equals(item.title, c.title, StringComparison.OrdinalIgnoreCase)),
                        740, token, i == focus.Length - 1);
                    if (!string.IsNullOrEmpty(card.fact))
                    {
                        var source = scenes.Find(s => s.Number == card.scene);
                        string quotation = card.proof?.Trim(' ', '«', '»', '"');
                        if (string.IsNullOrWhiteSpace(quotation) || source.Text.narration.IndexOf(quotation, StringComparison.OrdinalIgnoreCase) < 0)
                            card.fact = "";
                        else card.after = quotation;
                    }
                    cards.Add(card);
                }
                catch (InvalidOperationException ex) when (ex.InnerException is FormatException || ex.InnerException is ArgumentException)
                {
                    int index = i == 0 ? 3 : i == 1 ? 8 : 14;
                    cards.Add(new OutcomeCard { title = focus[i], before = State(scenes[Math.Max(0, index - 1)]),
                        after = State(scenes[index]), impact = scenes[index].Text.narration, scene = scenes[index].Number });
                }
            }
            return new StoryOutcome { cards = cards.ToArray() };
        }


        private static string Premise(Story story) => (story.Mode == "alternative"
            ? "Альтернативная история. Зафиксируй исходное положение и одно допущение автора. "
            : "Самостоятельная вымышленная история. ") + story.Prompt + "\nПожелания: " + story.Notes;

        private static string State(Scene scene) => string.IsNullOrWhiteSpace(scene.Text.state) ? scene.Text.narration : scene.Text.state;

        private static string History(List<Scene> scenes, bool full)
        {
            var result = new StringBuilder();
            foreach (var scene in scenes)
                result.AppendLine($"{scene.Number}. {scene.Text.title}: {(full ? scene.Text.narration : State(scene))}");
            return result.ToString();
        }

        private static string Fields(params string[] names) => ObjectSchema(null, names);
        private static string FieldsWithNumber(string integer, params string[] names) => ObjectSchema(integer, names);
        private static string ObjectSchema(string integer, string[] names)
        {
            var fields = new List<string>(Array.ConvertAll(names, name => $"\"{name}\":{{\"type\":\"string\"}}"));
            var required = new List<string>(Array.ConvertAll(names, name => $"\"{name}\""));
            if (integer != null)
            {
                fields.Add($"\"{integer}\":{{\"type\":\"integer\"}}");
                required.Add($"\"{integer}\"");
            }
            return "{\"type\":\"object\",\"properties\":{" + string.Join(",", fields) +
                "},\"required\":[" + string.Join(",", required) + "],\"additionalProperties\":false}";
        }

        private async Task<T> Ask<T>(string schema, string instructions, string prompt, Func<T, bool> valid,
            int maxTokens, CancellationToken token, bool release = false, int attempts = 3,
            Func<T, string> correction = null) where T : class
        {
            Exception last = null;
            string feedback = "";
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var input = new Request { model = files.textModel, system = instructions,
                    prompt = prompt + (attempt == 0 ? "" :
                        "\nПредыдущая попытка не прошла проверку. Сделай ответ короче и покажи новое действие. " + feedback) };
                input.options.num_predict = maxTokens + attempt * 350;
                input.options.temperature = 0.35f + attempt * 0.18f;
                if (release) input.keep_alive = 0;
                using (var request = new HttpRequestMessage(HttpMethod.Post, "generate"))
                {
                    request.Content = new StringContent(JsonUtility.ToJson(input).Replace("\"__SCHEMA__\"", schema), Encoding.UTF8, "application/json");
                    try
                    {
                        var response = JsonUtility.FromJson<Reply>(await Send(request, 240, token));
                        if (response?.done_reason == "length")
                            throw new FormatException("Ollama достиг лимита длины ответа.");
                        var result = JsonUtility.FromJson<T>(response?.response ?? "");
                        if (result != null && valid(result)) return result;
                        feedback = result == null ? "" : correction?.Invoke(result) ?? "";
                        throw new FormatException("Ответ не прошёл проверку структуры или содержит повтор.");
                    }
                    catch (Exception ex) when (ex is IOException || ex is FormatException || ex is ArgumentException)
                    {
                        last = ex;
                    }
                }
            }
            throw new InvalidOperationException("Ollama не подготовил " + typeof(T).Name + ": " + last?.Message, last);
        }


        public async Task<byte[]> Media(SceneText scene, bool image, CancellationToken token, bool secondVoice = false)
        {
            CheckMedia(image, secondVoice);
            LastFrameNeedsReview = false;
            string temp = Path.Combine(Path.GetTempPath(), "StoryCinema-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                string output = Path.Combine(temp, image ? "frame.png" : "voice.wav");
                if (image)
                {
                    int attempts = string.IsNullOrWhiteSpace(files.frameReviewModel) ? 1 : 2;
                    for (int i = 0; i < attempts; i++)
                    {
                        if (File.Exists(output)) File.Delete(output);
                        await Execute(RequiredFile(files.imageExe), token, "-m", files.checkpoint,
                            "-p", i == 0 ? scene.visual : "Close-up of the main action, " + scene.visual,
                            "-W", "512", "-H", "320", "--steps", "4", "--cfg-scale", "1", "--sampling-method", "euler_a", "-s", "-1", "-o", output);
                        if (!File.Exists(output) || attempts == 1) break;
                        bool? matches = await CheckFrame(File.ReadAllBytes(output), scene.visual, token);
                        LastFrameNeedsReview = matches != true;
                        if (!LastFrameNeedsReview) break;
                    }
                }
                else
                {
                    string input = Path.Combine(temp, "text.txt");
                    File.WriteAllText(input, SpeechText.Prepare(scene.narration), new UTF8Encoding(false));
                    const string script = "import sys, wave; from piper import PiperVoice\n" +
                        "voice = PiperVoice.load(sys.argv[1], espeak_data_dir=sys.argv[2])\n" +
                        "with open(sys.argv[3], encoding='utf-8') as text, wave.open(sys.argv[4], 'wb') as audio:\n" +
                        "    voice.synthesize_wav(text.read(), audio)";
                    string piperHome = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(files.piperPython)),
                        "Lib", "site-packages", "piper", "espeak-ng-data");
                    await Execute(RequiredFile(files.piperPython), token, "-c", script, Voice(secondVoice), piperHome, input, output);
                }
                token.ThrowIfCancellationRequested();
                if (!File.Exists(output)) throw new IOException("Модель не создала " + Path.GetFileName(output) + ".");
                byte[] bytes = File.ReadAllBytes(output);
                if (image ? bytes.Length < 24 || bytes[0] != 137 || bytes[1] != 80 || bytes[2] != 78 || bytes[3] != 71 :
                    bytes.Length < 44 || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" || Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
                    throw new IOException("Модель вернула повреждённый медиафайл.");
                return bytes;
            }
            finally { Directory.Delete(temp, true); }
        }

        private async Task<bool?> CheckFrame(byte[] png, string description, CancellationToken token)
        {
            string focus = description.Length <= 270 ? description : description.Substring(0, 270);
            string question = "Describe what is clearly visible. Then answer Yes or No: " +
                "does the image show this physical action? " + focus;
            if (Regex.IsMatch(description, @"\b(woman|man|girl|boy|astronaut|person|her|his)\b", RegexOptions.IgnoreCase))
                question = "Describe what people are clearly visible. Then answer Yes or No: " +
                    "is a human visible and performing this action? " + focus;
            var query = new FrameReviewRequest { model = files.frameReviewModel,
                images = new[] { Convert.ToBase64String(png) },
                prompt = question };
            using (var request = new HttpRequestMessage(HttpMethod.Post, "generate"))
            {
                request.Content = new StringContent(JsonUtility.ToJson(query), Encoding.UTF8, "application/json");
                try
                {
                    string answer = JsonUtility.FromJson<Reply>(await Send(request, 45, token))?.response ?? "";
                    var matches = Regex.Matches(answer, @"(?:^|[.!?\n])\s*(yes|no)\b", RegexOptions.IgnoreCase);
                    return matches.Count == 0 ? (bool?)null :
                        matches[matches.Count - 1].Groups[1].Value.Equals("yes", StringComparison.OrdinalIgnoreCase);
                }
                catch (IOException) { return null; }
            }
        }

        private async Task Execute(string executable, CancellationToken token, params string[] args)
        {
            using (var process = new Process { StartInfo = new ProcessStartInfo {
                FileName = executable, Arguments = string.Join(" ", Array.ConvertAll(args, Quote)),
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            } })
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(12));
                token.ThrowIfCancellationRequested();
                process.Start();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                try
                {
                    while (!process.HasExited) await Task.Delay(100, timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) when (process.HasExited) { }
                    }
                    await Task.Run(() => process.WaitForExit());
                    token.ThrowIfCancellationRequested();
                    throw new IOException("Истекло время ожидания локальной модели.");
                }
                string log = (await stderr).Trim();
                string details = (await stdout).Trim();
                if (string.IsNullOrEmpty(log)) log = details;
                if (process.ExitCode != 0)
                    throw new IOException(Path.GetFileName(executable) + " (" + process.ExitCode + "): " +
                        log.Substring(Math.Max(0, log.Length - 600)));
            }
        }

        private static async Task<string> Send(HttpRequestMessage request, int seconds, CancellationToken token)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
                try
                {
                    using (var reply = await Http.SendAsync(request, timeout.Token))
                    {
                        string data = await reply.Content.ReadAsStringAsync();
                        if (!reply.IsSuccessStatusCode)
                            throw new IOException($"Ollama HTTP {(int)reply.StatusCode}: {data}");
                        return data;
                    }
                }
                catch (HttpRequestException ex) { throw new IOException(ex.Message, ex); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new IOException("Истекло время ожидания Ollama.");
                }
            }
        }

        private string RequiredFile(string relative)
        {
            if (string.IsNullOrWhiteSpace(relative)) throw new InvalidOperationException("Проверьте пути в models.json.");
            string path = Path.GetFullPath(Path.Combine(directory, relative));
            if (!File.Exists(path)) throw new FileNotFoundException("Не найден файл модели или движка: " + path);
            return path;
        }

        private static bool Field(string text, int max) => !string.IsNullOrWhiteSpace(text) && text.Trim().Length <= max;

        private static bool SimilarNarration(string first, string second)
        {
            var prior = new HashSet<string>(Regex.Split(first.ToLowerInvariant(), @"[^\p{L}\p{N}]+"));
            var next = new HashSet<string>(Regex.Split(second.ToLowerInvariant(), @"[^\p{L}\p{N}]+"));
            prior.Remove("");
            next.Remove("");
            int total = prior.Count + next.Count;
            prior.IntersectWith(next);
            return total > 0 && 2.0 * prior.Count / total >= 0.76;
        }
        private static string Quote(string value) => "\"" + Regex.Replace(value, @"(\\*)(""|$)", m =>
            m.Groups[1].Value + m.Groups[1].Value + (m.Groups[2].Value.Length > 0 ? "\\\"" : "")) + "\"";
    }
}
