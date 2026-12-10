using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

namespace AlternativeHistory
{
    public static class StoryBuild
    {
        private const string ScenePath = "Assets/AlternativeHistory/Main.unity";
        private const string PanelPath = "Assets/AlternativeHistory/StoryPanel.asset";
        private const string PlayerPath = "Build/AlternativeHistoryCinema/AlternativeHistory.exe";

        [InitializeOnLoadMethod]
        private static void PrepareProject()
        {
            if (Application.isBatchMode || File.Exists(ScenePath)) return;
            EditorApplication.delayCall += () =>
            {
                if (!File.Exists(ScenePath) && !EditorSceneManager.GetActiveScene().isDirty)
                {
                    ConfigurePlayer();
                    CreateScene();
                }
            };
        }

        [MenuItem("Alternative History/Open app scene")]
        public static void OpenAppScene()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            if (!File.Exists(ScenePath))
            {
                ConfigurePlayer();
                CreateScene();
            }
            else
            {
                var scene = EditorSceneManager.OpenScene(ScenePath);
                ConfigureDocument(scene);
            }
        }

        [MenuItem("Alternative History/Build Windows app")]
        public static void BuildWindows()
        {
            ConfigurePlayer();
            if (!File.Exists(ScenePath))
            {
                if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
                CreateScene();
            }
            else
            {
                var scene = SceneManager.GetSceneByPath(ScenePath);
                var openedForBuild = !scene.isLoaded;
                if (openedForBuild) scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Additive);
                ConfigureDocument(scene);
                if (openedForBuild) EditorSceneManager.CloseScene(scene, true);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(PlayerPath));
            var report = BuildPipeline.BuildPlayer(new[] { ScenePath }, PlayerPath,
                BuildTarget.StandaloneWindows64, BuildOptions.None);
            if (report.summary.result != BuildResult.Succeeded)
                throw new InvalidOperationException($"Windows build failed: {report.summary.result}");
            Debug.Log($"Windows build ready: {Path.GetFullPath(PlayerPath)}");
        }

        private static void ConfigurePlayer()
        {
            PlayerSettings.companyName = "Local Stories";
            PlayerSettings.productName = "Альтернативная история";
            PlayerSettings.defaultScreenWidth = 1366;
            PlayerSettings.defaultScreenHeight = 850;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.resizableWindow = true;
            PlayerSettings.runInBackground = true;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, ScriptingImplementation.Mono2x);
        }

        private static void CreateScene()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var cameraObject = new GameObject("Background");
            var camera = cameraObject.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color32(17, 18, 25, 255);
            camera.cullingMask = 0;
            cameraObject.tag = "MainCamera";

            var root = new GameObject("Alternative History");
            root.AddComponent<UIDocument>();
            root.AddComponent<StoryApp>();
            EditorSceneManager.SaveScene(scene, ScenePath);
            ConfigureDocument(scene);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
            AssetDatabase.SaveAssets();
        }

        private static void ConfigureDocument(Scene scene)
        {
            var panel = AssetDatabase.LoadAssetAtPath<PanelSettings>(PanelPath);
            if (panel == null)
            {
                panel = ScriptableObject.CreateInstance<PanelSettings>();
                panel.themeStyleSheet = Resources.Load<ThemeStyleSheet>("AlternativeHistory/DefaultRuntimeTheme");
                panel.scaleMode = PanelScaleMode.ConstantPixelSize;
                AssetDatabase.CreateAsset(panel, PanelPath);
            }

            var view = Resources.Load<VisualTreeAsset>("AlternativeHistory/StoryView");
            if (view == null) throw new InvalidOperationException("StoryView.uxml could not be loaded.");
            foreach (var root in scene.GetRootGameObjects())
            {
                if (!root.TryGetComponent<StoryApp>(out var app)) continue;
                var document = new SerializedObject(app.GetComponent<UIDocument>());
                document.FindProperty("m_PanelSettings").objectReferenceValue = panel;
                document.FindProperty("sourceAsset").objectReferenceValue = view;
                if (document.ApplyModifiedPropertiesWithoutUndo())
                {
                    EditorSceneManager.MarkSceneDirty(scene);
                    EditorSceneManager.SaveScene(scene);
                }
                return;
            }
            throw new InvalidOperationException("The app scene does not contain StoryApp.");
        }
    }
}
