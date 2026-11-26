using System;
using System.IO;
using StoryCinema;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

internal static class CinemaBuild
{
    private const string ScenePath = "Assets/Cinema.unity";

    [MenuItem("Кинолента/Собрать для Windows")]
    public static void Windows()
    {
        if (!File.Exists(ScenePath))
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var camera = new GameObject("Screen Camera").AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color32(16, 19, 26, 255);
            camera.gameObject.AddComponent<AudioListener>();
            new GameObject("Cinema").AddComponent<Cinema>();
            EditorSceneManager.SaveScene(scene, ScenePath);
        }

        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        PlayerSettings.companyName = "StoryCinema";
        PlayerSettings.productName = "StoryCinema";
        PlayerSettings.defaultScreenWidth = 1280;
        PlayerSettings.defaultScreenHeight = 760;
        PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
        PlayerSettings.runInBackground = true;
        AssetDatabase.SaveAssets();

        var report = BuildPipeline.BuildPlayer(new[] { ScenePath }, "Build/Release/StoryCinema.exe",
            BuildTarget.StandaloneWindows64, BuildOptions.None);
        if (report.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("Build failed: " + report.summary.result);
    }
}
