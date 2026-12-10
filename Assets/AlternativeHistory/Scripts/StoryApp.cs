using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace AlternativeHistory
{
    [RequireComponent(typeof(UIDocument))]
    public sealed class StoryApp : MonoBehaviour
    {
        private const string DraftMode = "Сценарный черновик";
        private const string RecommendedModel = "qwen3:4b-instruct-2507-q4_K_M";
        private const string QwenChoice = "Qwen 3 · 4B";
        private const string LocalFrames = "Локально · Z-Image";
        private const string CloudFrames = "В облаке · Kaggle";

        private readonly OllamaClient generator = new OllamaClient();
        private readonly OllamaClient discovery = new OllamaClient();
        private readonly List<string> customModels = new List<string>();
        private string customModelsFile;
        private MovieTheater theater;
        private StoryStore store;
        private StoryProject project;
        private int eventNumber = 1;
        private bool creating;
        private bool deleting;
        private bool loadingModels;
        private float operationStarted;
        private float nextComputeRefresh;
        private string operationLabel;

        private VisualElement compose;
        private VisualElement workspace;
        private VisualElement noticeRow;
        private ScrollView projects;
        private ScrollView timeline;
        private ScrollView eventDetail;
        private TextField premise;
        private TextField preference;
        private TextField createVisualStyle;
        private TextField projectVisualStyle;
        private TextField customModel;
        private VisualElement customModelRow;
        private DropdownField model;
        private DropdownField createVisualBackend;
        private DropdownField projectVisualBackend;
        private DropdownField revision;
        private Label modelStatus;
        private Label notice;
        private Label projectTitle;
        private Label projectMeta;
        private Label projectPreference;
        private Button addModel;
        private Button confirmModel;
        private Button saveVisualStyle;
        private Button refreshFrames;
        private Button regenerateFrames;
        private Foldout imageSettings;
        private Button newProject;
        private Button createProject;
        private Button example;
        private Button deleteProject;
        private Button cancelJob;
        private Button movieButton;

        private void Start()
        {
            var document = GetComponent<UIDocument>();
            var root = document.rootVisualElement;
            var styles = Resources.Load<StyleSheet>("AlternativeHistory/StoryStyles");
            if (document.panelSettings == null || root == null || styles == null || root.Q("compose") == null)
            {
                Debug.LogError("Не удалось открыть интерфейс. Проверьте StoryPanel, StoryView.uxml и StoryStyles.uss.");
                return;
            }

            if (!root.styleSheets.Contains(styles)) root.styleSheets.Add(styles);
            Bind(root);
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 60;
            var projectRoot = ProjectPaths.Root;
            var dataDirectory = Environment.GetEnvironmentVariable("ALT_HISTORY_DATA");
            if (string.IsNullOrWhiteSpace(dataDirectory))
                dataDirectory = Path.Combine(projectRoot, "Data", "Projects");
            store = new StoryStore(dataDirectory);
            customModelsFile = Path.Combine(dataDirectory, "custom-ollama-models.txt");
            if (FindObjectOfType<AudioListener>() == null) gameObject.AddComponent<AudioListener>();
            var sound = gameObject.AddComponent<AudioSource>();
            sound.playOnAwake = false;
            theater = new MovieTheater(root, sound, dataDirectory, ResolveModels());
            root.RegisterCallback<GeometryChangedEvent>(change =>
                root.EnableInClassList("compact-layout", change.newRect.width < 1020));
            ShowCompose(false);
            try
            {
                if (File.Exists(customModelsFile))
                    customModels.AddRange(File.ReadLines(customModelsFile).Where(name =>
                        !string.IsNullOrWhiteSpace(name) && name != RecommendedModel && name != QwenChoice)
                        .Distinct());
                UpdateModelChoices(QwenChoice);
            }
            catch (Exception error) { ShowNotice(error.Message, true); }
        }

        private void OnDisable()
        {
            generator.Cancel();
            discovery.Cancel();
            theater?.Close();
            StopAllCoroutines();
            creating = false;
        }

        private void Update()
        {
            if (creating) notice.text = $"{operationLabel}  {Mathf.FloorToInt(Time.unscaledTime - operationStarted)} с";
            if (Time.unscaledTime >= nextComputeRefresh)
            {
                nextComputeRefresh = Time.unscaledTime + 0.65f;
                var sample = ComputeGovernor.Shared.Snapshot;
                Application.targetFrameRate = sample.CpuPercent >= 85 || sample.GpuPercent >= 85 ? 30 : 60;
            }
            theater?.Tick();
        }

        private void Bind(VisualElement root)
        {
            compose = root.Q("compose");
            workspace = root.Q("workspace");
            noticeRow = root.Q("notice-row");
            projects = root.Q<ScrollView>("projects");
            timeline = root.Q<ScrollView>("timeline");
            eventDetail = root.Q<ScrollView>("event-detail");
            premise = root.Q<TextField>("premise");
            preference = root.Q<TextField>("preference");
            createVisualStyle = root.Q<TextField>("create-visual-style");
            projectVisualStyle = root.Q<TextField>("project-visual-style");
            createVisualBackend = root.Q<DropdownField>("create-visual-backend");
            projectVisualBackend = root.Q<DropdownField>("project-visual-backend");
            customModel = root.Q<TextField>("custom-model");
            customModelRow = root.Q("custom-model-row");
            model = root.Q<DropdownField>("model");
            revision = root.Q<DropdownField>("revision");
            modelStatus = root.Q<Label>("model-status");
            notice = root.Q<Label>("notice");
            projectTitle = root.Q<Label>("project-title");
            projectMeta = root.Q<Label>("project-meta");
            projectPreference = root.Q<Label>("project-preference");
            addModel = root.Q<Button>("add-model");
            confirmModel = root.Q<Button>("confirm-model");
            saveVisualStyle = root.Q<Button>("save-visual-style");
            imageSettings = root.Q<Foldout>("image-settings");
            refreshFrames = root.Q<Button>("refresh-frames");
            regenerateFrames = root.Q<Button>("regenerate-frames");
            newProject = root.Q<Button>("new-project");
            createProject = root.Q<Button>("create-project");
            example = root.Q<Button>("example");
            deleteProject = root.Q<Button>("delete-project");
            cancelJob = root.Q<Button>("cancel-job");
            movieButton = root.Q<Button>("watch-movie");

            customModelRow.style.display = DisplayStyle.None;
            foreach (var backend in new[] { createVisualBackend, projectVisualBackend })
            {
                backend.choices = new List<string> { LocalFrames, CloudFrames };
                backend.SetValueWithoutNotify(CloudFrames);
            }
            UpdateModelChoices(QwenChoice);
            modelStatus.text = "Модель создаёт сюжет через Ollama.";
            addModel.clicked += () =>
            {
                bool open = customModelRow.style.display == DisplayStyle.None;
                customModelRow.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
                if (open) customModel.Focus();
            };
            confirmModel.clicked += AddCustomModel;
            saveVisualStyle.clicked += SaveVisualStyle;
            refreshFrames.clicked += () =>
            {
                imageSettings.value = true;
                projectVisualStyle.Focus();
                ShowNotice("Укажи стиль и нажми «Перерисовать кадры».");
            };
            regenerateFrames.clicked += () => SaveFrameSettings(true);
            revision.RegisterValueChangedCallback(change => ApplyRevision(change.newValue));
            newProject.clicked += () => ShowCompose(true);
            example.clicked += () =>
            {
                premise.value = StoryCore.ExamplePremise;
                preference.value = StoryCore.ExamplePreference;
                premise.Focus();
            };
            createProject.clicked += CreateProject;
            deleteProject.clicked += DeleteProject;
            cancelJob.clicked += Dismiss;
            movieButton.clicked += () =>
            {
                if (project == null || creating) return;
                theater.Open(project, CurrentRevision, UpdateMovieButton, message => ShowNotice(message, true));
            };
        }

        private void UpdateModelChoices(string selected)
        {
            model.choices = new List<string> { QwenChoice };
            model.choices.AddRange(customModels);
            model.SetValueWithoutNotify(selected);
        }

        private void AddCustomModel()
        {
            if (loadingModels || creating) return;
            string requested = customModel.value?.Trim();
            if (string.IsNullOrEmpty(requested))
            {
                ShowNotice("Введи имя установленной модели Ollama, например имя:тег.", true);
                return;
            }
            loadingModels = true;
            confirmModel.SetEnabled(false);
            StartCoroutine(discovery.ListModels(models =>
            {
                loadingModels = false;
                confirmModel.SetEnabled(!creating);
                string installed = models.FirstOrDefault(name => string.Equals(name, requested, StringComparison.OrdinalIgnoreCase))
                    ?? models.FirstOrDefault(name => string.Equals(name, requested + ":latest", StringComparison.OrdinalIgnoreCase));
                if (installed == null)
                {
                    ShowNotice("Модель не найдена в Ollama. Установи или импортируй её в Ollama и введи её имя с тегом.", true);
                    return;
                }
                try
                {
                    if (installed != RecommendedModel && !customModels.Contains(installed))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(customModelsFile));
                        File.AppendAllLines(customModelsFile, new[] { installed });
                        customModels.Add(installed);
                    }
                    UpdateModelChoices(installed == RecommendedModel ? QwenChoice : installed);
                    customModel.value = "";
                    customModelRow.style.display = DisplayStyle.None;
                    ShowNotice("");
                }
                catch (Exception error) { ShowNotice(error.Message, true); }
            }, error =>
            {
                loadingModels = false;
                confirmModel.SetEnabled(!creating);
                ShowNotice(error, true);
            }));
        }

        private void ShowCompose(bool focus)
        {
            project = null;
            deleting = false;
            workspace.style.display = DisplayStyle.None;
            compose.style.display = DisplayStyle.Flex;
            ShowNotice("");
            RefreshLibrary();
            if (focus) premise.Focus();
        }

        private void OpenProject(StoryProject value, int number = 1)
        {
            deleting = false;
            project = value;
            eventNumber = number;
            compose.style.display = DisplayStyle.None;
            workspace.style.display = DisplayStyle.Flex;
            ShowNotice("");
            RenderWorkspace();
            RefreshLibrary();
        }

        private StoryRevision CurrentRevision => project.revisions.Single(item => item.number == project.activeRevision);

        private void RenderWorkspace()
        {
            projectTitle.text = project.premise;
            projectMeta.text = (string.IsNullOrEmpty(project.model)
                ? DraftMode : $"Создано ИИ · {project.model}") + "  /  15 событий";
            projectPreference.text = project.preference;
            projectVisualStyle.SetValueWithoutNotify(project.visualStyle ?? "");
            projectVisualBackend.SetValueWithoutNotify(project.visualBackend == "local" ? LocalFrames : CloudFrames);
            projectPreference.style.display = string.IsNullOrWhiteSpace(project.preference) ? DisplayStyle.None : DisplayStyle.Flex;
            revision.choices = project.revisions.OrderByDescending(item => item.number).Select(RevisionLabel).ToList();
            revision.SetValueWithoutNotify(RevisionLabel(CurrentRevision));
            UpdateMovieButton();
            RenderTimeline();
            RenderEvent();
        }

        private void RenderTimeline()
        {
            timeline.Clear();
            foreach (var item in CurrentRevision.events)
            {
                var button = MakeButton($"{item.number:00}   {item.title}", () => SelectEvent(item.number), "event-step");
                button.EnableInClassList("selected", item.number == eventNumber);
                timeline.Add(button);
            }
        }

        private void SelectEvent(int number)
        {
            deleting = false;
            eventNumber = number;
            ShowNotice("");
            for (var index = 0; index < timeline.contentContainer.childCount; index++)
                timeline.contentContainer[index].EnableInClassList("selected", index + 1 == number);
            RenderEvent();
        }

        private void RenderEvent()
        {
            var item = CurrentRevision.events[eventNumber - 1];
            eventDetail.Clear();
            eventDetail.scrollOffset = Vector2.zero;
            var card = Box("event-card");
            card.Add(Text($"Событие {item.number:00} / {StoryCore.EventCount}", "section-label"));
            card.Add(Text(item.title, "event-title"));
            card.Add(Text(string.IsNullOrEmpty(project.model) ? "Сценарный черновик · вымысел" : "Создано ИИ · вымысел", "event-meta"));
            card.Add(Text(item.text, "event-text"));
            var scene = Box("event-scene");
            scene.Add(Text("СЦЕНА", "section-label"));
            scene.Add(Text(item.scene, "event-text"));
            card.Add(scene);
            var cause = Box("event-cause");
            cause.Add(Text("ПРИЧИНА", "section-label"));
            cause.Add(Text(item.cause, "event-text"));
            if (item.causeRef > 0)
            {
                var previous = CurrentRevision.events[item.causeRef - 1];
                cause.Add(MakeButton($"Перейти к событию {previous.number:00}  ›", () => SelectEvent(previous.number), "button", "button-quiet"));
            }
            else
            {
                cause.Add(Text("Связано с исходным допущением", "event-meta"));
            }
            card.Add(cause);
            var actions = Box("actions");
            actions.Add(MakeButton("Редактировать", () => EditEvent(item), "button", "button-primary"));
            card.Add(actions);
            eventDetail.Add(card);
        }

        private void EditEvent(StoryEvent item)
        {
            eventDetail.Clear();
            eventDetail.scrollOffset = Vector2.zero;
            var card = Box("event-card", "edit-form");
            card.Add(Text($"Редактирование события {item.number:00}", "event-title"));
            card.Add(Text(item.number < StoryCore.EventCount
                ? "Начало ветки сохранится. Продолжение будет пересчитано."
                : "Изменится только последнее событие.", "event-meta"));
            var title = Field("Заголовок", item.title, 120);
            var body = Field("Текст", item.text, 1500, true);
            var scene = Field("Сцена", item.scene, 500, true);
            var cause = Field("Причина", item.cause, 400, true);
            card.Add(title);
            card.Add(body);
            card.Add(scene);
            card.Add(cause);
            var causes = new List<string> { "Исходное допущение" };
            causes.AddRange(CurrentRevision.events.Take(item.number - 1).Select(e => $"{e.number:00}  {e.title}"));
            var causeRef = new DropdownField("Связано с", causes, item.causeRef);
            card.Add(causeRef);
            var actions = Box("actions");
            actions.Add(MakeButton("Сохранить новую версию", () => Revise(new StoryEvent
            {
                number = item.number, title = title.value.Trim(), text = body.value.Trim(),
                scene = scene.value.Trim(), cause = cause.value.Trim(), causeRef = causeRef.index
            }), "button", "button-primary"));
            actions.Add(MakeButton("Закрыть правку", RenderEvent, "button", "button-quiet"));
            card.Add(actions);
            eventDetail.Add(card);
            title.Focus();
        }

        private void CreateProject()
        {
            try
            {
                var input = StoryCore.ValidateInput(premise.value, preference.value);
                var choice = model.value == QwenChoice ? RecommendedModel : model.value;
                var pending = new StoryProject
                {
                    schema = 1, id = Guid.NewGuid().ToString(), premise = input.Item1, preference = input.Item2,
                    model = choice, visualStyle = StoryCore.ValidateVisualStyle(createVisualStyle.value),
                    visualBackend = createVisualBackend.value == LocalFrames ? "local" : "kaggle",
                    createdAt = Now(), activeRevision = 1, revisions = new List<StoryRevision>()
                };
                Generate(pending, new List<StoryEvent>(), "Готовлю 15 событий…", events =>
                {
                    SaveRevision(pending, events, 0, 0);
                    premise.value = "";
                    preference.value = "";
                    createVisualStyle.value = "";
                    OpenProject(pending);
                });
            }
            catch (Exception error) { ShowNotice(error.Message, true); }
        }

        private void Revise(StoryEvent edited)
        {
            try
            {
                var previous = CurrentRevision;
                var prefix = previous.events.Take(edited.number - 1).Append(edited).ToList();
                StoryCore.ValidateEvents(prefix);
                var pending = CopyProject();
                Generate(pending, prefix, "Пересчитываю продолжение…", events =>
                {
                    SaveRevision(pending, events, previous.number, edited.number);
                    OpenProject(pending, edited.number);
                });
            }
            catch (Exception error) { ShowNotice(error.Message, true); }
        }

        private void Generate(StoryProject pending, List<StoryEvent> prefix, string label, Action<List<StoryEvent>> commit)
        {
            void Complete(List<StoryEvent> suffix)
            {
                SetBusy(false);
                try
                {
                    var events = prefix.Concat(suffix).ToList();
                    if (events.Count != StoryCore.EventCount) throw new InvalidOperationException("В ветке должно быть 15 событий.");
                    StoryCore.ValidateEvents(events);
                    commit(events);
                }
                catch (Exception error) { ShowNotice(error.Message, true); }
            }

            if (prefix.Count == StoryCore.EventCount) Complete(new List<StoryEvent>());
            else if (string.IsNullOrEmpty(pending.model))
                Complete(StoryCore.GenerateDraft(pending.premise, pending.preference, prefix));
            else
            {
                operationLabel = label;
                operationStarted = Time.unscaledTime;
                SetBusy(true);
                ShowNotice(label);
                StartCoroutine(generator.Generate(pending.premise, pending.preference, prefix, pending.model, Complete, error =>
                {
                    SetBusy(false);
                    ShowNotice(error, true);
                }));
            }
        }

        private void SaveRevision(StoryProject pending, List<StoryEvent> events, int parent, int edited)
        {
            var version = pending.revisions.Count == 0 ? 1 : pending.revisions.Max(item => item.number) + 1;
            pending.activeRevision = version;
            pending.updatedAt = Now();
            pending.revisions.Add(new StoryRevision
            {
                number = version, parent = parent, edited = edited, createdAt = pending.updatedAt, events = events
            });
            store.Save(pending);
        }

        private void ApplyRevision(string label)
        {
            if (project == null || creating) return;
            var choice = project.revisions.FirstOrDefault(item => RevisionLabel(item) == label);
            if (choice == null || choice.number == project.activeRevision) return;
            try
            {
                var pending = CopyProject();
                pending.activeRevision = choice.number;
                pending.updatedAt = Now();
                store.Save(pending);
                OpenProject(pending, eventNumber);
            }
            catch (Exception error)
            {
                revision.SetValueWithoutNotify(RevisionLabel(CurrentRevision));
                ShowNotice(error.Message, true);
            }
        }

        private void DeleteProject()
        {
            if (project == null || creating) return;
            if (!deleting)
            {
                deleting = true;
                deleteProject.text = "Подтвердить удаление";
                ShowNotice("Удалить проект со всеми сохранёнными версиями?");
                return;
            }
            try
            {
                store.Delete(project.id);
                ShowCompose(true);
            }
            catch (Exception error) { ShowNotice(error.Message, true); }
        }

        private void Dismiss()
        {
            if (creating)
            {
                generator.Cancel();
                SetBusy(false);
                ShowNotice("Генерация отменена. Сохранённые версии доступны в библиотеке.");
                return;
            }
            deleting = false;
            ShowNotice("");
        }

        private void ShowNotice(string message, bool error = false)
        {
            notice.text = message;
            noticeRow.style.display = string.IsNullOrEmpty(message) ? DisplayStyle.None : DisplayStyle.Flex;
            noticeRow.EnableInClassList("is-error", error);
            cancelJob.style.display = creating || deleting ? DisplayStyle.Flex : DisplayStyle.None;
            if (!deleting) deleteProject.text = "Удалить проект";
        }

        private void SetBusy(bool value)
        {
            creating = value;
            foreach (var control in new VisualElement[]
                     { projects, timeline, eventDetail, newProject, createProject, example, deleteProject, movieButton, revision,
                         premise, preference, createVisualStyle, projectVisualStyle, saveVisualStyle, addModel, customModelRow,
                         createVisualBackend, projectVisualBackend, refreshFrames, regenerateFrames })
                control.SetEnabled(!value);
            model.SetEnabled(!value && !loadingModels);
            confirmModel.SetEnabled(!value && !loadingModels);
        }

        private void SaveVisualStyle() => SaveFrameSettings(false);

        private void SaveFrameSettings(bool regenerate)
        {
            if (project == null || creating) return;
            try
            {
                string style = StoryCore.ValidateVisualStyle(projectVisualStyle.value);
                string backend = projectVisualBackend.value == LocalFrames ? "local" : "kaggle";
                if (!regenerate && string.Equals(project.visualStyle ?? "", style, StringComparison.Ordinal)
                    && (project.visualBackend == "local") == (backend == "local")) return;
                var pending = CopyProject();
                pending.visualStyle = style;
                pending.visualBackend = backend;
                pending.updatedAt = Now();
                if (regenerate && theater.HasFilm(project, CurrentRevision))
                {
                    var revision = CurrentRevision;
                    pending.revisions[pending.revisions.IndexOf(revision)] = new StoryRevision
                    {
                        number = revision.number, parent = revision.parent, edited = revision.edited,
                        createdAt = revision.createdAt, events = revision.events,
                        visualTake = checked(revision.visualTake + 1)
                    };
                }
                store.Save(pending);
                OpenProject(pending, eventNumber);
                if (regenerate)
                    theater.Open(project, CurrentRevision, UpdateMovieButton, message => ShowNotice(message, true));
                else ShowNotice("Настройки кадров сохранены.");
            }
            catch (Exception error) { ShowNotice(error.Message, true); }
        }

        private void RefreshLibrary()
        {
            projects.Clear();
            try
            {
                var library = store.List();
                if (library.Count == 0) projects.Add(Text("Здесь появятся сохранённые проекты.", "empty"));
                foreach (var item in library)
                {
                    var entry = MakeButton(item.premise, () => OpenProject(item), "project-entry");
                    entry.tooltip = item.premise;
                    entry.EnableInClassList("selected", item.id == project?.id);
                    projects.Add(entry);
                }
            }
            catch (Exception error) { ShowNotice(error.Message, true); }
        }

        private StoryProject CopyProject() => new StoryProject
        {
            schema = project.schema, id = project.id, premise = project.premise, preference = project.preference,
            model = project.model, visualStyle = project.visualStyle, visualBackend = project.visualBackend,
            createdAt = project.createdAt, updatedAt = project.updatedAt,
            activeRevision = project.activeRevision, revisions = new List<StoryRevision>(project.revisions)
        };

        private void UpdateMovieButton()
        {
            bool ready = theater.HasFilm(project, CurrentRevision);
            bool previous = ready || theater.HasPreviousFrames(project, CurrentRevision);
            movieButton.text = ready ? "Смотреть фильм  ▶" : "Собрать фильм  ▶";
            refreshFrames.style.display = previous ? DisplayStyle.Flex : DisplayStyle.None;
            regenerateFrames.style.display = previous ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private static string ResolveModels()
        {
            var configured = Environment.GetEnvironmentVariable("ALT_HISTORY_MODELS");
            if (!string.IsNullOrWhiteSpace(configured)) return configured;
            return Path.Combine(ProjectPaths.Root, "LocalModels");
        }

        private static string RevisionLabel(StoryRevision value) => value.edited == 0
            ? $"Версия {value.number}" : $"Версия {value.number} · правка события {value.edited}";

        private static string Now() => DateTime.UtcNow.ToString("o");

        private static Label Text(string text, string style)
        {
            var label = new Label(text);
            label.AddToClassList(style);
            return label;
        }

        private static VisualElement Box(params string[] styles)
        {
            var element = new VisualElement();
            foreach (var style in styles) element.AddToClassList(style);
            return element;
        }

        private static Button MakeButton(string text, Action action, params string[] styles)
        {
            var button = new Button(action) { text = text };
            foreach (var style in styles) button.AddToClassList(style);
            return button;
        }

        private static TextField Field(string label, string value, int maxLength, bool multiline = false)
        {
            var input = new TextField(label) { value = value, maxLength = maxLength, multiline = multiline };
            input.AddToClassList("story-input");
            input.EnableInClassList("edit-multiline", multiline);
            return input;
        }
    }
}
