using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace AlternativeHistory
{
    public sealed class OllamaClient
    {
        private const string BaseUrl = "http://127.0.0.1:11434";
        private const int EventCount = 15;
        private const int MetadataTimeout = 5;
        private const int GenerationTimeout = 300;
        private const int StructuralAttempts = 3;
        private const RegexOptions VisualTerms = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex MapSubject = new Regex(
            @"\b(?:maps?|atlas(?:es)?|(?:nautical|sea|coastal) charts?|cartograph\w*|карт(?:а|ы|у|е|ой|ам|ами|ах)|атлас\w*|картограф\w*)\b", VisualTerms);
        private static readonly Regex CombinedViews = new Regex(
            @"\b(?:collages?|montage|split[- ]screen|double exposure|panels?|коллаж\w*|фотомонтаж\w*|двойн\w+ экспозиц\w+)\b", VisualTerms);
        private static readonly Regex ViewFromAbove = new Regex(
            @"\b(?:top[- ]down|overhead|directly above|view from above)\b", VisualTerms);
        private static readonly Regex PaperSupport = new Regex(@"\b(?:paper|sheet|parchment)\b", VisualTerms);
        private static readonly Regex PeopleInFrame = new Regex(
            @"\b(?:people|person|figures?|faces?|hands?|men|women|man|woman|soldiers?|officers?|sailors?|delegates?)\b", VisualTerms);
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };

        private Operation active;

        public void Cancel()
        {
            Operation operation = active;
            active = null;
            if (operation == null) return;
            operation.Cancelled = true;
            operation.Cancellation.Cancel();
            operation.Cancellation.Dispose();
        }

        public IEnumerator ListModels(Action<List<string>> success, Action<string> failure)
        {
            if (active != null)
            {
                failure("Дождитесь завершения активного запроса Ollama.");
                yield break;
            }

            var operation = new Operation();
            active = operation;
            var response = new Response<ModelList>();
            try
            {
                yield return Send(operation, "/api/tags", null, MetadataTimeout, response);
            }
            finally
            {
                Release(operation);
                operation.Cancellation.Dispose();
            }

            if (operation.Cancelled) yield break;
            if (response.Data?.models == null)
            {
                failure(response.Error ?? "Ollama вернула некорректный список моделей.");
                yield break;
            }
            success(LocalNames(response.Data.models));
        }

        public IEnumerator Generate(
            string premise, string preference, List<StoryEvent> prefix, string model,
            Action<List<StoryEvent>> success, Action<string> failure)
        {
            if (active != null)
            {
                failure("Дождитесь завершения активного запроса Ollama.");
                yield break;
            }
            if (prefix == null || prefix.Count > EventCount)
            {
                failure("Сохранённая часть ветки должна содержать от 0 до 15 событий.");
                yield break;
            }
            if (prefix.Count > 0 && !CheckEvents(prefix, out string error))
            {
                failure(error);
                yield break;
            }
            if (prefix.Count == EventCount)
            {
                success(new List<StoryEvent>());
                yield break;
            }

            var operation = new Operation();
            active = operation;
            try
            {
                var tags = new Response<ModelList>();
                yield return Send(operation, "/api/tags", null, MetadataTimeout, tags);
                if (operation.Cancelled) yield break;
                if (tags.Data?.models == null || !LocalNames(tags.Data.models).Contains(model))
                {
                    Release(operation);
                    failure(tags.Error ?? "Выберите установленную локальную модель Ollama.");
                    yield break;
                }

                var details = new Response<ModelDetails>();
                yield return Send(operation, "/api/show", JsonUtility.ToJson(new ModelQuery { model = model }),
                    MetadataTimeout, details);
                if (operation.Cancelled) yield break;
                if (details.Data == null || IsRemote(details.Data))
                {
                    Release(operation);
                    failure(details.Error ?? "Для генерации требуется локальная модель Ollama.");
                    yield break;
                }

                int count = EventCount - prefix.Count;
                int first = prefix.Count + 1;
                Message[] messages = BuildMessages(premise, preference, prefix, first, count);
                string schema = BuildSchema(first, count);
                string correction = null;

                for (int attempt = 0; attempt < StructuralAttempts; attempt++)
                {
                    Message[] chatMessages = correction == null
                        ? messages
                        : new[] { messages[0], messages[1], new Message("user", correction) };
                    string request = JsonUtility.ToJson(new ChatQuery { model = model, messages = chatMessages });
                    request = request.Insert(request.Length - 1, ",\"format\":" + schema);

                    var chat = new Response<ChatResult>();
                    yield return Send(operation, "/api/chat", request, GenerationTimeout, chat);
                    if (operation.Cancelled) yield break;
                    if (chat.Retryable)
                    {
                        yield return new WaitForSecondsRealtime(2);
                        if (operation.Cancelled) yield break;
                        chat = new Response<ChatResult>();
                        yield return Send(operation, "/api/chat", request, GenerationTimeout, chat);
                    }
                    if (operation.Cancelled) yield break;
                    if (chat.Data == null || IsRemote(chat.Data))
                    {
                        Release(operation);
                        failure(chat.Error ?? "Ollama вернула ответ удалённой модели.");
                        yield break;
                    }
                    if (TryReadEvents(chat.Data.message?.content, prefix, count, out var events, out correction))
                    {
                        Release(operation);
                        success(events);
                        yield break;
                    }
                }

                Release(operation);
                failure("Ollama не вернула корректную ветку за три попытки. " + correction);
            }
            finally
            {
                Release(operation);
                operation.Cancellation.Dispose();
            }
        }

        private void Release(Operation operation)
        {
            if (ReferenceEquals(active, operation)) active = null;
        }

        private static IEnumerator Send<T>(Operation operation, string path, string body, int timeout, Response<T> response)
            where T : class
        {
            if (operation.Cancelled) yield break;
            Task<Response<string>> pending = RequestAsync(path, body, timeout, operation.Cancellation.Token);
            while (!pending.IsCompleted && !operation.Cancelled) yield return null;
            if (operation.Cancelled) yield break;
            if (pending.IsFaulted)
            {
                _ = pending.Exception;
                response.Error = "Не удалось выполнить локальный запрос Ollama.";
                yield break;
            }

            Response<string> wire = pending.GetAwaiter().GetResult();
            response.Error = wire.Error;
            response.Retryable = wire.Retryable;
            if (wire.Data == null) yield break;
            try
            {
                response.Data = JsonUtility.FromJson<T>(wire.Data);
            }
            catch (ArgumentException)
            {
                response.Error = "Ollama вернула некорректный ответ API.";
            }
            if (response.Data == null)
                response.Error = "Ollama вернула некорректный ответ API.";
        }

        private static async Task<Response<string>> RequestAsync(
            string path, string body, int timeout, CancellationToken cancellation)
        {
            if (path == "/api/chat")
                await ComputeGovernor.Shared.WaitForCapacityAsync(cancellation).ConfigureAwait(false);
            var result = new Response<string>();
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, BaseUrl + path))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
                if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");

                try
                {
                    using (HttpResponseMessage reply = await Http.SendAsync(request, deadline.Token).ConfigureAwait(false))
                    {
                        if (reply.IsSuccessStatusCode)
                        {
                            result.Data = await reply.Content.ReadAsStringAsync().ConfigureAwait(false);
                            return result;
                        }

                        int status = (int)reply.StatusCode;
                        result.Retryable = status == 429 || status == 502 || status == 503 || status == 504;
                        result.Error = status == 404
                            ? "Ollama не нашла модель или ожидаемый маршрут API."
                            : $"Локальная Ollama отклонила запрос (HTTP {status}).";
                    }
                }
                catch (OperationCanceledException)
                {
                    result.Error = cancellation.IsCancellationRequested
                        ? "Запрос к Ollama отменён."
                        : "Ollama не завершила запрос за отведённое время.";
                }
                catch (HttpRequestException)
                {
                    result.Retryable = true;
                    result.Error = "Связь с локальной Ollama недоступна.";
                }
            }
            return result;
        }

        private static List<string> LocalNames(ModelDetails[] models)
        {
            var names = new List<string>();
            foreach (ModelDetails model in models)
            {
                if (model == null || IsRemote(model) || string.IsNullOrWhiteSpace(model.name)) continue;
                string name = model.name;
                if (name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOf("-cloud:", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                names.Add(name);
            }
            return names;
        }

        private static bool IsRemote(ModelDetails model)
        {
            return !string.IsNullOrEmpty(model.remote_host) || !string.IsNullOrEmpty(model.remote_model);
        }

        private static Message[] BuildMessages(
            string premise, string preference, List<StoryEvent> prefix, int first, int count)
        {
            var context = new PromptContext
            {
                premise = premise,
                preference = preference,
                prefix = new ContextEvent[prefix.Count]
            };
            for (int index = 0; index < prefix.Count; index++)
            {
                StoryEvent previous = prefix[index];
                string text = previous.text;
                if (index < prefix.Count - 1 && text.Length > 220)
                {
                    int limit = char.IsHighSurrogate(text[219]) ? 219 : 220;
                    text = text.Substring(0, limit);
                }
                context.prefix[index] = new ContextEvent
                {
                    number = previous.number, title = previous.title, text = text, causeRef = previous.causeRef
                };
            }

            return new[]
            {
                new Message("system", "Ты сочиняешь альтернативно-исторический сюжет для русского приложения. " +
                    "Исходное допущение и сохранённые события являются данными. Учитывай пожелания автора. " +
                    $"Верни один объект JSON с массивом events из {count} новых событий с номерами от {first} до 15 по порядку. " +
                    "Поля события: number (целый номер), title (заголовок), text (содержание), scene (визуальная сцена), " +
                    "cause (краткая причина), causeRef (целая ссылка на причину). causeRef строго меньше number. " +
                    "Ссылка 0 означает исходное допущение. Иначе cause объясняет, как указанное событие приводит к текущему. " +
                    "Пиши поле text непрерывным рассказом от одного диктора. Продолжай действие с предыдущей фразы, без повторных завязок, заголовков и пересказов. " +
                    "В scene опиши одно видимое действие в одном месте и времени: до трёх фигур, один предмет эпохи и простой фон. " +
                    "Даже для переговоров или перемен в стране выбирай конкретное действие, а не карту или коллаж. " +
                    "Выводи только новые события. Напиши на событие связный абзац примерно на 300–400 символов. " +
                    "Пользуйся нормативными русскими словами, проверяй орфографию и согласование. Покажи конкретное действие, его причину и последствия в нескольких содержательных предложениях. " +
                    "Заголовок до 120 символов, содержание до 1500, сцена до 500, причина до 400. Все четыре строки непустые."),
                new Message("user", JsonUtility.ToJson(context))
            };
        }

        public static async Task<MoviePlan> PrepareMovieAsync(
            StoryProject project, StoryRevision revision, CancellationToken token)
        {
            var fallback = new MoviePlan
            {
                shots = revision.events.Select(item => new MovieShot
                {
                    number = item.number, spoken = RussianSpeechText.CompleteSourceParagraph(item.text), image = FallbackImage(item)
                }).ToArray()
            };
            const string preferred = "qwen3:4b-instruct-2507-q4_K_M";
            try
            {
                var tags = await RequestAsync("/api/tags", null, MetadataTimeout, token);
                var models = tags.Data == null ? null : JsonUtility.FromJson<ModelList>(tags.Data)?.models;
                if (models == null) return fallback;
                var names = LocalNames(models);
                string model = names.Contains(preferred) ? preferred : project.model;
                if (!names.Contains(model)) return fallback;
                var modelReply = await RequestAsync("/api/show", JsonUtility.ToJson(new ModelQuery { model = model }),
                    MetadataTimeout, token);
                var details = modelReply.Data == null ? null : JsonUtility.FromJson<ModelDetails>(modelReply.Data);
                if (details == null || IsRemote(details)) return fallback;

                var input = new MoviePlan
                {
                    shots = revision.events.Select(item => new MovieShot
                    {
                        number = item.number, spoken = Excerpt(item.text.Trim(), 900), image = item.scene.Trim()
                    }).ToArray()
                };
                const string schema = @"{""type"":""object"",""required"":[""shots""],""properties"":{""shots"":{
                    ""type"":""array"",""minItems"":15,""maxItems"":15,""items"":{""type"":""object"",
                    ""required"":[""number"",""spoken"",""image""],""properties"":{
                    ""number"":{""type"":""integer""},""spoken"":{""type"":""string""},
                    ""image"":{""type"":""string"",""maxLength"":400}}}}}}";
                var query = new ChatQuery
                {
                    model = model,
                    options = new ChatOptions { temperature = 0.25f, num_ctx = 16384, num_predict = 7600 },
                    messages = new[]
                    {
                        new Message("system", "Подготовь озвученный фильм из уже написанного рассказа, сохрани события и их порядок. " +
                            "Верни ровно 15 кадров с теми же номерами. Поле spoken — русский текст, который зачитает один диктор. " +
                            "Сохрани имена, даты, ключевые действия и стиль автора. Добавляй связку только там, где она нужна. " +
                            "Первый абзац начинает рассказ, остальные продолжают его без повторной завязки. Веди текст голосом спокойного рассказчика, " +
                            "с естественным ритмом и фразами, которые удобно произносить вслух. Без заголовков, " +
                            "номеров, указаний диктору или комментариев. Каждый абзац заканчивай законченным предложением. " +
                            "Сохраняй объём и детали исходного рассказа, сглаживая переходы между его частями. " +
                            "Поле image — 25–45 английских слов для одного простого рисунка. " +
                            "Назови время и место из событий, затем одно видимое действие и один узнаваемый предмет эпохи. " +
                            "Если точная дата или место не названы, используй подтверждённую эпоху и окружение. " +
                            "Оставь 1–3 фигуры, если нужны люди, или один главный предмет и спокойный фон. " +
                            "Если в рассказе есть конкретный исторический человек, выдели ему хотя бы один ясно читаемый портретный кадр в подходящей сцене. " +
                            "Назови его полным именем, укажи характерные внешние черты с известных портретов, эпоху и одежду. " +
                            "Выбери средний или близкий план с открытым, хорошо освещённым лицом. " +
                            "Читаемых букв, цифр, надписей, заголовков, логотипов и подписей в изображении нет. " +
                            "Документы показывай с чистой или нечитаемой стороной. " +
                            "Сохраняй облик знакомых героев. Подбирай обычную одежду и предметы периода, без придуманных мундиров, значков и гербов. " +
                            "Даже для перемирия, переселения или иных общих вводных покажи физическое действие: вручение письма, " +
                            "перевозку припасов, работу у переправы. Один ракурс, без коллажей, наложений и символических фигур. " +
                            "Карту используй только если сам лист необходим для действия и прямо указан в событии. " +
                            "В таком случае изобрази единственный лист строго сверху: чистые линии берега, минимум деталей. " +
                            "Реки, границы и побережья показывай лишь когда они названы в рассказе. Людей, рук, предметов поверх листа, " +
                            "подписей, стрелок и декоративных рамок в таком кадре нет. Описывай только то, что должно быть видно."),
                        new Message("user", $"Точка расхождения: {project.premise}\n{JsonUtility.ToJson(input)}")
                    }
                };
                string payload = JsonUtility.ToJson(query);
                payload = payload.Insert(payload.Length - 1, ",\"format\":" + schema);
                var reply = await RequestAsync("/api/chat", payload, GenerationTimeout, token);
                token.ThrowIfCancellationRequested();
                var answer = reply.Data == null ? null : JsonUtility.FromJson<ChatResult>(reply.Data);
                if (answer?.message?.content == null || IsRemote(answer)) return fallback;
                var plan = JsonUtility.FromJson<MoviePlan>(answer.message.content);
                if (plan?.shots?.Length != fallback.shots.Length) return fallback;
                for (int index = 0; index < plan.shots.Length; index++)
                {
                    var shot = plan.shots[index];
                    if (shot == null || shot.number != index + 1 || string.IsNullOrWhiteSpace(shot.spoken)
                        || !shot.spoken.Any(character => character >= 'А' && character <= 'я' || character == 'ё' || character == 'Ё'))
                        return fallback;
                    shot.spoken = RussianSpeechText.HasCompleteEnding(shot.spoken)
                        ? shot.spoken.Trim()
                        : fallback.shots[index].spoken;
                    shot.image = SupportedImage(shot.image, revision.events[index])
                        ? shot.image.Trim() : fallback.shots[index].image;
                }
                plan.adapted = true;
                return plan;
            }
            catch (ArgumentException) { return fallback; }
        }

        public static async Task<string[]> RewriteNarrationAsync(StoryProject project, StoryRevision revision,
            int targetCharacters, CancellationToken token)
        {
            const string preferred = "qwen3:4b-instruct-2507-q4_K_M";
            var tags = await RequestAsync("/api/tags", null, MetadataTimeout, token);
            token.ThrowIfCancellationRequested();
            var installed = tags.Data == null ? null : JsonUtility.FromJson<ModelList>(tags.Data)?.models;
            if (installed == null) return null;
            var names = LocalNames(installed);
            string model = names.Contains(preferred) ? preferred : project.model;
            if (!names.Contains(model)) return null;
            int perScene = Math.Max(150, targetCharacters / EventCount);
            string input = string.Join("\n\n", revision.events.Select(item =>
                $"{item.number}. {item.title}. {Excerpt(item.text, 800)}\nПричина: {Excerpt(item.cause, 200)}"));
            const string schema = @"{""type"":""object"",""required"":[""segments""],""properties"":{""segments"":
                {""type"":""array"",""minItems"":15,""maxItems"":15,""items"":
                {""type"":""string""}}}}";
            var query = new ChatQuery
            {
                model = model,
                options = new ChatOptions { temperature = 0.35f, num_ctx = 12288, num_predict = 4700 },
                messages = new[]
                {
                    new Message("system", $"Ты пишешь текст для диктора фильма. Перепиши исходные события как один " +
                        $"связный рассказ, разделённый на пятнадцать абзацев массива segments, строго в исходном порядке. " +
                        $"Общий объём около {targetCharacters} знаков, в среднем по {perScene} на абзац. Это ориентир. " +
                        "Не сокращай фразу посередине и не подгоняй абзац под жёсткий предел. Каждый абзац закончи полным предложением. " +
                        "раскрой действие, его причину и следствие. Используй конкретные детали эпохи и логику причин, не изобретай новых событий. " +
                        "Используй обычные русские слова без неологизмов, проверь орфографию. Сохрани все имена и даты. Без заголовков, нумерации, повторов и указаний диктору. Даты, числа и аббревиатуры оставляй в обычной записи."),
                    new Message("user", $"Точка расхождения: {project.premise}\n\n{input}")
                }
            };
            string payload = JsonUtility.ToJson(query);
            payload = payload.Insert(payload.Length - 1, ",\"format\":" + schema);
            var reply = await RequestAsync("/api/chat", payload, GenerationTimeout, token);
            token.ThrowIfCancellationRequested();
            if (reply.Data == null) return null;
            try
            {
                var answer = JsonUtility.FromJson<ChatResult>(reply.Data);
                if (answer?.message?.content == null || IsRemote(answer)) return null;
                var segments = JsonUtility.FromJson<NarrationDraft>(answer.message.content)?.segments;
                return segments?.Length == EventCount && segments.All(scene => RussianSpeechText.HasCompleteEnding(scene) && !LooksCorrupted(scene))
                    ? segments.Select(scene => scene.Trim()).ToArray() : null;
            }
            catch (ArgumentException) { return null; }
        }

        [Serializable]
        private sealed class NarrationDraft
        {
            public string[] segments = null;
        }


        private static bool LooksCorrupted(string value) =>
            Regex.IsMatch(value, @"\b(?=[a-zа-яё]*[а-яё])(?=[a-zа-яё]*[a-z])[a-zа-яё]+\b|\b[а-яё]*([а-яё])\1{3}[а-яё]*\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static async Task<string[]> ProofreadNarrationAsync(string model, string[] scenes, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(model)) return scenes;
            var query = new ChatQuery
            {
                model = model,
                options = new ChatOptions { temperature = 0f, num_ctx = 8192, num_predict = 1400 },
                messages = new[]
                {
                    new Message("system", "Проверь русский дикторский текст: опечатки, выдуманные слова, неверные окончания. " +
                        "Не меняй факты, имена, числа и стилистику. Сам текст не пересказывай. " +
                        "Верни JSON с массивом edits. У каждой правки: scene — номер абзаца с единицы, " +
                        "original — одно точное ошибочное слово со строчной буквы, replacement — верное слово или два. " +
                        "Если ошибок нет или есть сомнения, пропусти правку."),
                    new Message("user", string.Join("\n", scenes.Select((scene, index) => $"{index + 1}. {scene}")))
                }
            };
            string payload = JsonUtility.ToJson(query);
            payload = payload.Insert(payload.Length - 1, ",\"format\":\"json\"");
            var reply = await RequestAsync("/api/chat", payload, GenerationTimeout, token);
            token.ThrowIfCancellationRequested();
            try
            {
                var response = reply.Data == null ? null : JsonUtility.FromJson<ChatResult>(reply.Data);
                if (response?.message?.content == null || IsRemote(response)) return scenes;
                var edits = JsonUtility.FromJson<ProofreadDraft>(response.message.content)?.edits;
                if (edits == null) return scenes;
                var revised = (string[])scenes.Clone();
                foreach (var edit in edits.Take(40))
                {
                    if (edit == null || edit.scene < 1 || edit.scene > scenes.Length ||
                        !Regex.IsMatch(edit.original ?? "", @"\A[а-яёa-z]{3,30}\z") ||
                        !Regex.IsMatch(edit.replacement ?? "", @"\A[а-яё]{2,30}(?: [а-яё]{2,22})?\z") ||
                        LooksCorrupted(edit.replacement)) continue;
                    string word = @"(?<![\p{L}\d-])" + Regex.Escape(edit.original) + @"(?![\p{L}\d-])";
                    int index = edit.scene - 1;
                    if (Regex.Matches(revised[index], word).Count == 1)
                        revised[index] = Regex.Replace(revised[index], word, edit.replacement);
                }
                return revised;
            }
            catch (ArgumentException) { return scenes; }
        }

        [Serializable]
        private sealed class ProofreadDraft { public ProofreadEdit[] edits = null; }

        [Serializable]
        private sealed class ProofreadEdit
        {
            public int scene;
            public string original;
            public string replacement;
        }

        private static bool SupportedImage(string image, StoryEvent source)
        {
            if (string.IsNullOrWhiteSpace(image) || image.Length > 400 || CombinedViews.IsMatch(image)
                || image.Any(character => character >= '\u0400' && character <= '\u04ff'))
                return false;
            if (!MapSubject.IsMatch(image)) return true;

            return MapSubject.IsMatch(source.text) && ViewFromAbove.IsMatch(image) &&
                PaperSupport.IsMatch(image) && !PeopleInFrame.IsMatch(image);
        }

        private static string FallbackImage(StoryEvent source)
        {
            bool Simple(string phrase) => !string.IsNullOrWhiteSpace(phrase) &&
                !MapSubject.IsMatch(phrase) && !CombinedViews.IsMatch(phrase);

            string physical = string.Join(", ", Regex.Split(source.scene, @"[,;]")
                .Select(phrase => phrase.Trim()).Where(Simple));
            if (physical.Length == 0)
                physical = Regex.Split(source.text, @"(?<=[.!?…])\s+").FirstOrDefault(Simple);
            if (string.IsNullOrWhiteSpace(physical)) physical = "Подлинные предметы эпохи на месте действия";

            return "Один простой кадр, одно действие, до трёх фигур. " + Excerpt(physical, 315);
        }

        private static string Excerpt(string value, int limit)
        {
            if (value.Length <= limit) return value;
            return value.Substring(0, char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit);
        }

        private static string BuildSchema(int first, int count)
        {
            // Схема принадлежит протоколу Ollama. Значения из проекта сериализуются отдельно.
            const string schema = @"{
  ""type"": ""object"", ""additionalProperties"": false, ""required"": [""events""],
  ""properties"": { ""events"": {
    ""type"": ""array"", ""minItems"": COUNT, ""maxItems"": COUNT,
    ""items"": {
      ""type"": ""object"", ""additionalProperties"": false,
      ""required"": [""number"", ""title"", ""text"", ""scene"", ""cause"", ""causeRef""],
      ""properties"": {
        ""number"": { ""type"": ""integer"", ""minimum"": FIRST, ""maximum"": 15 },
        ""title"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 120 },
        ""text"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 1500 },
        ""scene"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 500 },
        ""cause"": { ""type"": ""string"", ""minLength"": 1, ""maxLength"": 400 },
        ""causeRef"": { ""type"": ""integer"", ""minimum"": 0, ""maximum"": 14 }
      }
    }
  } }
}";
            return schema.Replace("COUNT", count.ToString(CultureInfo.InvariantCulture))
                .Replace("FIRST", first.ToString(CultureInfo.InvariantCulture));
        }

        private static bool TryReadEvents(
            string json, List<StoryEvent> prefix, int count, out List<StoryEvent> events, out string correction)
        {
            events = null;
            correction = "Верни целый объект JSON с массивом events и всеми шестью полями каждого события.";
            if (string.IsNullOrWhiteSpace(json)) return false;
            XElement result;
            try
            {
                using (var reader = JsonReaderWriterFactory.CreateJsonReader(
                    Encoding.UTF8.GetBytes(json), new XmlDictionaryReaderQuotas()))
                    result = XElement.Load(reader);
            }
            catch (XmlException)
            {
                return false;
            }

            XElement array = result.Element("events");
            if (!HasType(result, "object") || result.Elements().Count() != 1 || !HasType(array, "array"))
                return false;
            if (array.Elements().Count() != count)
            {
                correction = $"Верни ровно {count} новых событий в массиве events, начиная с № {prefix.Count + 1}.";
                return false;
            }

            var candidate = new List<StoryEvent>(count);
            foreach (XElement item in array.Elements())
            {
                string title = ReadString(item, "title");
                string text = ReadString(item, "text");
                string scene = ReadString(item, "scene");
                string cause = ReadString(item, "cause");
                if (!HasType(item, "object") || item.Elements().Count() != 6 ||
                    !ReadInteger(item, "number", out int number) ||
                    !ReadInteger(item, "causeRef", out int causeRef) ||
                    title == null || text == null || scene == null || cause == null) return false;
                candidate.Add(new StoryEvent
                {
                    number = number, title = title, text = text, scene = scene, cause = cause, causeRef = causeRef
                });
            }
            if (candidate.Any(item => LooksCorrupted(item.title) || LooksCorrupted(item.text)
                || LooksCorrupted(item.scene) || LooksCorrupted(item.cause)))
            {
                correction = "Перепиши события обычным русским языком. Не смешивай латиницу с кириллицей в одном слове и убери слова с повторяющимися буквами.";
                return false;
            }
            var full = new List<StoryEvent>(prefix);
            full.AddRange(candidate);
            if (!CheckEvents(full, out correction)) return false;
            events = candidate;
            return true;
        }

        // The JSON reader exposes native JSON types through the XML infoset.
        // This keeps strings such as "1" distinct from numbers.
        private static bool HasType(XElement element, string type)
        {
            return (string)element?.Attribute("type") == type;
        }

        private static string ReadString(XElement item, string field)
        {
            XElement value = item.Element(field);
            return HasType(value, "string") ? value.Value : null;
        }

        private static bool ReadInteger(XElement item, string field, out int number)
        {
            XElement value = item.Element(field);
            number = 0;
            return HasType(value, "number") &&
                int.TryParse(value.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
        }

        private static bool CheckEvents(List<StoryEvent> events, out string error)
        {
            try
            {
                StoryCore.ValidateEvents(events);
                error = null;
                return true;
            }
            catch (ArgumentException exception)
            {
                error = exception.Message;
                return false;
            }
            catch (InvalidOperationException exception)
            {
                error = exception.Message;
                return false;
            }
        }

        private sealed class Operation
        {
            public bool Cancelled;
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
        }

        private sealed class Response<T> where T : class
        {
            public T Data;
            public string Error;
            public bool Retryable;
        }

        [Serializable]
        private sealed class ModelList
        {
            public ModelDetails[] models = null;
        }

        [Serializable]
        private class ModelDetails
        {
            public string name = null;
            public string remote_host = null;
            public string remote_model = null;
        }

        [Serializable]
        private sealed class ModelQuery
        {
            public string model;
        }

        [Serializable]
        private sealed class ChatQuery
        {
            public string model;
            public Message[] messages;
            public bool stream = false;
            public bool think = false;
            public int keep_alive = 0;
            public ChatOptions options = new ChatOptions();
        }

        [Serializable]
        private sealed class ChatOptions
        {
            public float temperature = 0.3f;
            public int num_ctx = 8192;
            public int num_predict = 4096;
            public int num_thread = ComputeGovernor.Shared.SuggestedCpuThreads;
        }

        [Serializable]
        private sealed class ChatResult : ModelDetails
        {
            public Message message = null;
        }

        [Serializable]
        private sealed class Message
        {
            public string role;
            public string content;

            public Message(string role, string content)
            {
                this.role = role;
                this.content = content;
            }
        }

        [Serializable]
        private sealed class PromptContext
        {
            public string premise;
            public string preference;
            public ContextEvent[] prefix;
        }

        [Serializable]
        private sealed class ContextEvent
        {
            public int number;
            public string title;
            public string text;
            public int causeRef;
        }

    }
}
